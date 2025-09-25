using DailyMix.Worker;
using DotNetEnv;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

try { Env.Load(".env"); } catch { }

var builder = Host.CreateApplicationBuilder(args);

// Serilog
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .CreateLogger();

builder.Logging.ClearProviders();
builder.Logging.AddSerilog(Log.Logger, dispose: true);

// ---------------------- Konsol Menüsü ----------------------
while (args.Length == 0) // argüman verilmemişse menü göster
{
    Console.WriteLine();
    Console.WriteLine("=== DailyMix ===");
    Console.WriteLine("[0] Reset .env (sil + yeniden olustur)");
    Console.WriteLine("[1] Init (.env olustur/guncelle)");
    Console.WriteLine("[2] Auth (refresh token al ve dosyaya yaz)");
    Console.WriteLine("[3] Run worker");
    Console.WriteLine("[4] Run now (force today)");
    Console.WriteLine("[Q] Quit");
    Console.Write("Secim: ");
    var key = (Console.ReadLine() ?? "").Trim().ToUpperInvariant();

    if (key == "0")
    {
        // .env'i sil, sonra sihirbazı calistir
        var envPath = Path.Combine(AppContext.BaseDirectory, ".env");
        try
        {
            if (File.Exists(envPath))
            {
                File.Delete(envPath);
                Console.WriteLine($"✔ .env silindi: {envPath}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("`.env` silinemedi: " + ex.Message);
        }

        using var lf = LoggerFactory.Create(lb => lb.AddSerilog(Log.Logger, dispose: false));
        var msLogger = lf.CreateLogger("SetupWizard");
        await SetupWizard.RunAsync(builder.Configuration, msLogger, CancellationToken.None);

        // yeni .env’yi tekrar yükle
        try { Env.Load(".env"); } catch { }
    }
    else if (key == "1")
    {
        using var lf = LoggerFactory.Create(lb => lb.AddSerilog(Log.Logger, dispose: false));
        var msLogger = lf.CreateLogger("SetupWizard");
        await SetupWizard.RunAsync(builder.Configuration, msLogger, CancellationToken.None);
        try { Env.Load(".env"); } catch { }
    }
    else if (key == "2")
    {
        Console.Write("Refresh token dosya adi [enter = refresh_token.txt]: ");
        var outFile = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(outFile)) outFile = "refresh_token.txt";
        var outPath = Path.Combine(AppContext.BaseDirectory, outFile);

        using var lf = LoggerFactory.Create(lb => lb.AddSerilog(Log.Logger, dispose: false));
        var msLogger = lf.CreateLogger("AuthBootstrap");
        await AuthBootstrap.RunAsync(builder.Configuration, msLogger, outPath, CancellationToken.None);
    }
    else if (key == "3")
    {
        // normal calistir
        break;
    }
    else if (key == "4")
    {
        // ----------- RUN NOW (BUGÜN HEMEN ÇALIŞTIR) -----------
        // state-daily.json'ı sil (veya dün olarak yaz) → worker ilk turda koşsun
        var exeDir = AppContext.BaseDirectory;
        var statePath = Path.Combine(exeDir, "state-daily.json");
        try
        {
            if (File.Exists(statePath))
            {
                File.Delete(statePath);
                Console.WriteLine($"✔ Cleared: {statePath}");
            }
            else
            {
                Console.WriteLine("ℹ state-daily.json yok; zaten ilk çalıştırma gibi davranılacak.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("state-daily.json silinemedi: " + ex.Message);
        }

        // worker'ı başlat
        break;
    }
    else if (key == "Q")
    {
        Log.CloseAndFlush();
        return;
    }
    else
    {
        Console.WriteLine("Geçersiz seçim.");
    }
}

// ------------- Otomatik sihirbaz: eksik yapılandırma varsa -------------
if (NeedWizard(builder.Configuration))
{
    using var lf = LoggerFactory.Create(lb => lb.AddSerilog(Log.Logger, dispose: false));
    var msLogger = lf.CreateLogger("SetupWizard");
    await SetupWizard.RunAsync(builder.Configuration, msLogger, CancellationToken.None);
    try { Env.Load(".env"); } catch { }
}

// Hosted service
builder.Services.AddHostedService<Worker>();

var app = builder.Build();

try
{
    Log.Information("DailyMix starting...");
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Host terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

// ---------------------- Helpers ----------------------
static bool NeedWizard(IConfiguration cfg)
{
    var cid = cfg["Spotify:ClientId"];
    var secret = cfg["Spotify:ClientSecret"];
    var redirect = cfg["Spotify:RedirectUri"];
    if (string.IsNullOrWhiteSpace(cid) || string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(redirect))
        return true;

    var exeDir = AppContext.BaseDirectory;
    var dailyCfgPath = Path.Combine(exeDir, "daily-config.json");
    if (!File.Exists(dailyCfgPath))
        return true;

    return false;
}
