using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace DailyMix.Worker;

internal static class Setup
{
    private const string EnvFile = ".env";

    public static async Task RunAsync()
    {
        Console.WriteLine("=== DailyMix İlk Kurulum ===");

        Console.Write("Spotify ClientId: ");
        var clientId = ReadLineNonEmpty();

        Console.Write("Spotify ClientSecret: ");
        var clientSecret = ReadLineNonEmpty(hidden: true);

        Console.Write("RedirectUri [enter = http://127.0.0.1:5000/callback]: ");
        var redirect = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(redirect))
            redirect = "http://127.0.0.1:5000/callback";

        // .env: "Spotify__X" => IConfiguration’da "Spotify:X"
        var sb = new StringBuilder();
        sb.AppendLine($"Spotify__ClientId={clientId}");
        sb.AppendLine($"Spotify__ClientSecret={clientSecret}");
        sb.AppendLine($"Spotify__RedirectUri={redirect}");

        await File.WriteAllTextAsync(EnvFile, sb.ToString(), Encoding.UTF8);

        Console.WriteLine($"\n✔ .env yazıldı: {Path.GetFullPath(EnvFile)}");
    }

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
}
