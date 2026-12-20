using System.Runtime.InteropServices;
using AnexarPdf.Core.Configuration;
using AnexarPdf.Core.Logging;

namespace AnexarPdf.Service.Spooler;

public sealed record PrintJobMetadata(string? DocumentName, string? UserName);

public sealed class SpoolerMetadataReader
{
    private readonly RotatingFileLogger _logger;

    public SpoolerMetadataReader(RotatingFileLogger logger)
    {
        _logger = logger;
    }

    public PrintJobMetadata TryGetActiveJobMetadata()
    {
        IntPtr printerHandle = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;

        try
        {
            if (!OpenPrinter(AppConstants.PrinterName, out printerHandle, IntPtr.Zero) || printerHandle == IntPtr.Zero)
            {
                return new PrintJobMetadata(null, null);
            }

            EnumJobs(printerHandle, 0, 16, 1, IntPtr.Zero, 0, out uint bytesNeeded, out _);
            if (bytesNeeded == 0)
            {
                return new PrintJobMetadata(null, null);
            }

            buffer = Marshal.AllocHGlobal((int)bytesNeeded);
            if (!EnumJobs(printerHandle, 0, 16, 1, buffer, bytesNeeded, out _, out uint jobsReturned)
                || jobsReturned == 0)
            {
                return new PrintJobMetadata(null, null);
            }

            int structSize = Marshal.SizeOf<JOB_INFO_1>();
            JOB_INFO_1? bestJob = null;

            for (int i = 0; i < jobsReturned; i++)
            {
                IntPtr entryPtr = IntPtr.Add(buffer, i * structSize);
                var job = Marshal.PtrToStructure<JOB_INFO_1>(entryPtr);

                // Prioriza trabajos actualmente imprimiendo (JOB_STATUS_PRINTING = 0x10)
                if ((job.Status & 0x00000010u) != 0)
                {
                    bestJob = job;
                    break;
                }

                bestJob ??= job;
            }

            if (bestJob is null)
            {
                return new PrintJobMetadata(null, null);
            }

            return new PrintJobMetadata(bestJob.Value.pDocument, bestJob.Value.pUserName);
        }
        catch (Exception ex)
        {
            _logger.Warn($"No se pudieron consultar metadatos del Spooler: {ex.Message}");
            return new PrintJobMetadata(null, null);
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }

            if (printerHandle != IntPtr.Zero)
            {
                ClosePrinter(printerHandle);
            }
        }
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumJobs(
        IntPtr hPrinter,
        uint firstJob,
        uint noJobs,
        uint level,
        IntPtr pJob,
        uint cbBuf,
        out uint pcbNeeded,
        out uint pcReturned);

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort Year;
        public ushort Month;
        public ushort DayOfWeek;
        public ushort Day;
        public ushort Hour;
        public ushort Minute;
        public ushort Second;
        public ushort Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JOB_INFO_1
    {
        public uint JobId;
        public string? pPrinterName;
        public string? pMachineName;
        public string? pUserName;
        public string? pDocument;
        public string? pDatatype;
        public string? pStatus;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint TotalPages;
        public uint PagesPrinted;
        public SYSTEMTIME Submitted;
    }
}
