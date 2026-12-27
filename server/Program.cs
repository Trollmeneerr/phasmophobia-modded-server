using Microsoft.Extensions.Logging.Console;
using PhasmoServer;
using PhasmoServer.Photon;
using PhasmoServer.Security;
using PhasmoServer.Services;
using PhasmoServer.Voice;

int? port = null;
try
{
    var config = new ServerConfig();
    port = config.Port;
    if (ReadyMade.Active) ReadyMade.CheckPortFree(config.Port);
    // The ready-made program may be started from any folder, so nothing is read from the current one.
    var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = args, ContentRootPath = ReadyMade.Active ? ReadyMade.Folder : null });
    builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
    if (ReadyMade.Active)
    {
        // Errors at start are told in plain words below.
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting", LogLevel.None);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Critical);
        builder.Logging.AddConsole(o => o.FormatterName = "plain").AddConsoleFormatter<PlainLog, ConsoleFormatterOptions>();
        // Ctrl+C shouldn't wait long for players who are still connected.
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(3));
    }
    builder.WebHost.UseKestrelHttpsConfiguration();
    builder.WebHost.ConfigureKestrel(k =>
    {
        k.Limits.MaxRequestBodySize = 8 * 1024 * 1024;
        k.Limits.MaxConcurrentConnections = 512;
        k.ListenAnyIP(config.Port, l =>
        {
            l.UsePhoton(k.ApplicationServices.GetRequiredService<Access>(), k.ApplicationServices.GetRequiredService<PhotonServer>(), k.ApplicationServices.GetRequiredService<VoiceRelay>());
            l.UseHttps(config.Certificate);
            l.UseSecurePhoton(k.ApplicationServices.GetRequiredService<Access>(), k.ApplicationServices.GetRequiredService<PhotonServer>(), k.ApplicationServices.GetRequiredService<VoiceRelay>());
        });
    });
    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton<Access>();
    builder.Services.AddSingleton<PhotonServer>();
    builder.Services.AddSingleton<VoiceRelay>();
    builder.Services.AddHostedService(s => s.GetRequiredService<VoiceRelay>());
    builder.Services.AddSingleton<BadgeStore>();
    builder.Services.AddSingleton<CloudCodeFiles>();
    builder.Services.AddSingleton<MapStore>();

    // One module per online service the game uses. To support another call, add or extend a module.
    builder.Services.AddSingleton<IServiceModule, AuthModule>();
    builder.Services.AddSingleton<IServiceModule, PlayerNamesModule>();
    builder.Services.AddSingleton<IServiceModule, RemoteConfigModule>();
    builder.Services.AddSingleton<IServiceModule, CloudCodeModule>();
    builder.Services.AddSingleton<IServiceModule, LeaderboardsModule>();
    builder.Services.AddSingleton<IServiceModule, MapsModule>();

    var app = builder.Build();
    var access = app.Services.GetRequiredService<Access>();
    app.Use(async (http, next) =>
    {
        Entry entry = access.Check(http.Request.Headers[Access.Header].ToString(), http.Connection.RemoteIpAddress);
        if (entry == Entry.Fine) await next(http);
        else
        {
            bool wrong = entry == Entry.WrongPassword;
            int status = wrong ? 401 : 429;
            await Results.Json(new { title = wrong ? "WRONG_PASSWORD" : "TOO_MANY_TRIES", status, code = status,
                detail = wrong ? "The server's password is missing or wrong" : "Too many wrong passwords, try again in a minute" }, statusCode: status).ExecuteAsync(http);
        }
    });
    var modules = app.Services.GetServices<IServiceModule>().ToDictionary(m => m.Host);
    // The mod rewrites https://<host>/<path> to https://<this server>/<host>/<path>.
    app.Map("/{host}/{**path}", async (HttpContext http, string host, string? path) =>
    {
        var call = new ServiceCall(http, http.Request.Method, "/" + path);
        IResult? result = modules.TryGetValue(host, out var module) ? await module.Handle(call) : null;
        if (result != null)
        {
            if (!module!.LogsItself) app.Logger.LogInformation("{Method} {Host}{Path}", call.Method, host, call.Path);
            return result;
        }
        app.Logger.LogWarning("UNHANDLED {Method} {Host}{Path}", call.Method, host, call.Path);
        return Results.Json(new { title = "NOT_FOUND", detail = "Not available on this private server", status = 404, code = 54 }, statusCode: 404);
    });

    app.Logger.LogInformation("Phasmophobia Private Server {Version}", ReadyMade.Version);
    RemoteConfigModule.CreateFile(config);
    app.Services.GetRequiredService<CloudCodeFiles>(); // copies the default answer files into the data folder
    await app.StartAsync();
    app.Logger.LogInformation("Players connect to: {Address}", config.Address);
    app.Logger.LogInformation("Server code: {Code}", access.Code);
    if (access.Open) app.Logger.LogWarning("There is no password: anyone with the address can join and upload maps. Set SERVER_PASSWORD in {File}", config.SettingsFile);
    else app.Logger.LogInformation("Players also need the password. It is in {File}. Invite: <address>:<port>#<password>.<server code>", config.SettingsFile);
    app.Logger.LogInformation("Server ready");
    // Written past the log, because the invite has the password in it.
    if (ReadyMade.Active) Console.WriteLine(ReadyMade.StartScreen(config, access));
    await app.WaitForShutdownAsync();
}
catch (Exception ex) when (ReadyMade.Active)
{
    ReadyMade.ShowError(ex, port);
    ReadyMade.WaitForKey();
    Environment.ExitCode = 1;
}
