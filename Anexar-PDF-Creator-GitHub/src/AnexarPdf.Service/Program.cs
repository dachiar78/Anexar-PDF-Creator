using AnexarPdf.Core.Configuration;
using AnexarPdf.Core.Logging;
using AnexarPdf.Core.Pdf;
using AnexarPdf.Service.Interop;
using AnexarPdf.Service.Ipc;
using AnexarPdf.Service.Spooler;
using AnexarPdf.Service.Workers;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = AppConstants.ServiceName;
});

builder.Services.AddSingleton(_ => new RotatingFileLogger(
    AppConstants.ServiceLogsDirectory,
    "service"));
builder.Services.AddSingleton<PdfMergerService>();
builder.Services.AddSingleton<SpoolerMetadataReader>();
builder.Services.AddSingleton<SessionLauncher>();
builder.Services.AddSingleton<JobPipeBroker>();
builder.Services.AddHostedService<TcpPrintListenerWorker>();

var host = builder.Build();
await host.RunAsync();
