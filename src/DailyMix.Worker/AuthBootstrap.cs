using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SpotifyAPI.Web;
using System.Net;
using System.Text;

namespace DailyMix.Worker;

internal static class AuthBootstrap
{
    public static async Task RunAsync(
        IConfiguration config,
        ILogger logger,
        string outputRefreshTokenFile,
        CancellationToken ct)
    {
        var clientId = config["Spotify:ClientId"]?.Trim();
        var clientSecret = config["Spotify:ClientSecret"]?.Trim();
        var redirectUri = (config["Spotify:RedirectUri"] ?? "http://127.0.0.1:5000/callback").Trim();

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            throw new InvalidOperationException("Spotify ClientId/ClientSecret ayarlı değil. Önce --init ile .env oluşturun.");

        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out _))
            throw new InvalidOperationException($"Geçersiz RedirectUri: '{redirectUri}'. Spotify Dashboard allowlist ile birebir aynı olmalı.");

        // Gerekli scope’lar
        var scopes = new[]
{
    Scopes.UserReadRecentlyPlayed,
    Scopes.UserTopRead,
    Scopes.UserLibraryRead,   // opsiyonel ama tavsiye
    Scopes.PlaylistModifyPrivate,
    Scopes.PlaylistModifyPublic
};



        // 1) Login URL
        var login = new LoginRequest(new Uri(redirectUri), clientId, LoginRequest.ResponseType.Code)
        {
            Scope = scopes
        };
        var loginUri = login.ToUri();

        // 2) (Varsa) local callback dinleyicisi
        HttpListener? listener = null;
        bool listenerStarted = false;
        try
        {
            listener = new HttpListener();
            var prefix = redirectUri.EndsWith("/") ? redirectUri : redirectUri + "/";
            listener.Prefixes.Add(prefix);
            listener.Start();
            listenerStarted = true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "HttpListener başlatılamadı, manuel yapıştırma moduna geçilecek.");
        }

        // 3) Tarayıcıyı aç
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = loginUri.ToString(),
                UseShellExecute = true
            });
        }
        catch
        {
            logger.LogWarning("Tarayıcı açılamadı. Bu URL’yi kopyalayıp kendiniz açın: {Url}", loginUri);
            Console.WriteLine("Bu URL’yi tarayıcıda açın:");
            Console.WriteLine(loginUri);
        }

        string? code = null;
        string? error = null;

        if (listenerStarted && listener is not null)
        {
            // 4) Redirect’i yakala
            var ctx = await listener.GetContextAsync();
            var qs = ctx.Request.QueryString;
            code = qs.Get("code");
            error = qs.Get("error");

            var html = "<html><body style='font-family: sans-serif'>Spotify yetkilendirme tamamlandı. Bu sekmeyi kapatabilirsiniz.</body></html>";
            var bytes = Encoding.UTF8.GetBytes(html);
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.OutputStream.Close();
            ctx.Response.Close();
            listener.Stop();
        }
        else
        {
            // Listener yoksa: tam redirect URL'sini yapıştır
            Console.WriteLine();
            Console.WriteLine("Tarayıcıda izin verdikten sonra yönlendirildiğiniz TAM URL’yi yapıştırın:");
            var pasted = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(pasted) && Uri.TryCreate(pasted, UriKind.Absolute, out var pastedUri))
            {
                var q = System.Web.HttpUtility.ParseQueryString(pastedUri.Query);
                code = q.Get("code");
                error = q.Get("error");
            }
        }

        if (!string.IsNullOrEmpty(error))
            throw new InvalidOperationException("Spotify auth error: " + error);
        if (string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("Authorization code alınamadı.");

        // 5) Kodu access/refresh token ile değiş
        var oAuth = new OAuthClient();
        var token = await oAuth.RequestToken(
            new AuthorizationCodeTokenRequest(clientId, clientSecret, code, new Uri(redirectUri)),
            ct);

        if (string.IsNullOrWhiteSpace(token.RefreshToken))
            throw new InvalidOperationException("Refresh token alınamadı. Dashboard’daki RedirectUri ve scope’ları kontrol edin.");

        // 6) Refresh token’ı dosyaya yaz
        await File.WriteAllTextAsync(outputRefreshTokenFile, token.RefreshToken, Encoding.UTF8);

        logger.LogInformation("✔ Refresh token kaydedildi: {Path}", Path.GetFullPath(outputRefreshTokenFile));
        Console.WriteLine($"✔ Refresh token kaydedildi: {Path.GetFullPath(outputRefreshTokenFile)}");
    }
}
