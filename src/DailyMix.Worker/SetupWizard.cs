using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DailyMix.Worker;

internal static class SetupWizard
{
    private const string EnvFile = ".env";
    private const string DailyConfigFile = "daily-config.json";

    public static async Task RunAsync(IConfiguration config, ILogger logger, CancellationToken ct)
    {
        Console.WriteLine("=== DailyMix Kurulum Sihirbazı ===\n");

        // 1) Spotify kimlik bilgileri (.env)
        var cid = config["Spotify:ClientId"];
        var secret = config["Spotify:ClientSecret"];
        var redirect = config["Spotify:RedirectUri"];

        if (string.IsNullOrWhiteSpace(cid) ||
            string.IsNullOrWhiteSpace(secret) ||
            string.IsNullOrWhiteSpace(redirect))
        {
            Console.WriteLine("Spotify uygulama bilgilerini girin:");
            Console.Write("ClientId: ");
            cid = ReadLineNonEmpty();

            Console.Write("ClientSecret: ");
            secret = ReadLineNonEmpty(hidden: true);

            Console.Write("RedirectUri [enter = http://127.0.0.1:5000/callback]: ");
            redirect = Console.ReadLine();
            if (string.IsNullOrWhiteSpace(redirect))
                redirect = "http://127.0.0.1:5000/callback";

            var sb = new StringBuilder();
            sb.AppendLine($"Spotify__ClientId={cid}");
            sb.AppendLine($"Spotify__ClientSecret={secret}");
            sb.AppendLine($"Spotify__RedirectUri={redirect}");
            await File.WriteAllTextAsync(EnvFile, sb.ToString(), Encoding.UTF8, ct);

            Console.WriteLine($"\n✔ .env kaydedildi: {Path.GetFullPath(EnvFile)}");
        }
        else
        {
            Console.WriteLine("Spotify bilgileri zaten ayarlı (.env).");
        }

        // 2) Refresh token (dosya)
        var exeDir = AppContext.BaseDirectory;
        var defaultToken = "refresh_token.txt";
        Console.Write($"\nRefresh token dosya adı [enter = {defaultToken}]: ");
        var tokenFile = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(tokenFile)) tokenFile = defaultToken;
        var tokenPath = Path.Combine(exeDir, tokenFile);

        if (!File.Exists(tokenPath))
        {
            Console.WriteLine("Spotify’a yetkilendirme alınacak (tarayıcı açılacak)...");
            using var lf = LoggerFactory.Create(lb => lb.AddConsole());
            var msLogger = lf.CreateLogger("AuthBootstrap");
            // .env yeni yazıldıysa Configuration’ı tazeleyelim
            var fresh = BuildFreshConfig();
            await AuthBootstrap.RunAsync(fresh, msLogger, tokenPath, ct);
        }
        else
        {
            Console.WriteLine($"Refresh token zaten var: {tokenPath}");
        }

        // 3) Hedef playlist (paylaşım linki/ID) ve PickCount (kaç şarkı)
        DailyConfig cfg;
        var cfgPath = Path.Combine(exeDir, DailyConfigFile);

        if (File.Exists(cfgPath))
        {
            cfg = JsonSerializer.Deserialize<DailyConfig>(File.ReadAllText(cfgPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                  ?? new DailyConfig();
            Console.WriteLine("\ndaily-config.json mevcut; güncellemek istersen yeni değer gir, geçmek için Enter.");
        }
        else
        {
            cfg = new DailyConfig();
            Console.WriteLine("\nDailyMix hedef bilgilerini girin:");
        }

        Console.Write("Playlist linki/ID (paylaşım kodu): ");
        var raw = Console.ReadLine();
        if (!string.IsNullOrWhiteSpace(raw))
            cfg.TargetPlaylistId = NormalizePlaylistId(raw.Trim());

        Console.Write($"PickCount (kaç şarkı) [enter = {cfg.PickCount}]: ");
        var pickRaw = Console.ReadLine();
        if (int.TryParse(pickRaw, out var pick) && pick > 0)
            cfg.PickCount = pick;

        cfg.RefreshTokenFile = tokenFile;

        File.WriteAllText(cfgPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"✔ daily-config.json kaydedildi: {cfgPath}");

        Console.WriteLine("\nKurulum tamam. Uygulama günlük işi belirtilen saatlerde çalıştıracak.");
    }

    private static IConfiguration BuildFreshConfig() =>
        new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();

    private static string ReadLineNonEmpty(bool hidden = false)
    {
        if (!hidden)
        {
            while (true)
            {
                var s = Console.ReadLine();
                if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
                Console.Write("Boş olamaz, tekrar girin: ");
            }
        }
        else
        {
            var sb = new StringBuilder();
            ConsoleKeyInfo k;
            while ((k = Console.ReadKey(intercept: true)).Key != ConsoleKey.Enter)
            {
                if (k.Key == ConsoleKey.Backspace && sb.Length > 0) sb.Length--;
                else if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
            }
            Console.WriteLine();
            var s = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(s)) { Console.Write("Boş olamaz, tekrar girin: "); return ReadLineNonEmpty(true); }
            return s;
        }
    }

    private static string NormalizePlaylistId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        raw = raw.Trim();

        const string prefix = "spotify:playlist:";
        if (raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            raw = raw[prefix.Length..];

        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var i = Array.IndexOf(segs, "playlist");
            if (i >= 0 && i + 1 < segs.Length) raw = segs[i + 1];
            var q = raw.IndexOf('?', StringComparison.Ordinal);
            if (q >= 0) raw = raw[..q];
        }
        else
        {
            var q = raw.IndexOf('?', StringComparison.Ordinal);
            if (q >= 0) raw = raw[..q];
        }

        return raw;
    }
}
