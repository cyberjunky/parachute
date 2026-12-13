using Microsoft.Extensions.Logging.EventLog;
using Pbs.Core.Config;
using Pbs.Core.Native;
using Pbs.Service;

// VSS writers call back into the requester; COM security must be set before any COM use.
Win32.InitializeComSecurityForVss();
AppPaths.EnsureDataDirectory();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = AppPaths.ServiceName);
builder.Services.Configure<EventLogSettings>(s =>
{
    s.SourceName = AppPaths.ServiceName;
    s.LogName = "Application";
});
builder.Logging.AddFilter<EventLogLoggerProvider>("Pbs", LogLevel.Information);
builder.Logging.AddFilter<EventLogLoggerProvider>("Microsoft", LogLevel.Warning);

builder.Services.AddSingleton<JobRunner>();
builder.Services.AddSingleton<Scheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<JobRunner>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Scheduler>());
builder.Services.AddHostedService<PipeServer>();
builder.Services.AddHostedService<StorageMonitor>();
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));

var host = builder.Build();
if (AppPaths.MovedAside is { } moved)
    host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Pbs.Service").LogWarning("{Message}", moved);
host.Run();
return 0;
