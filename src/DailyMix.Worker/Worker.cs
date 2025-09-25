using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SpotifyAPI.Web; // SpotifyAPI.Web (NuGet)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DailyMix.Worker
{
    public class Worker : BackgroundService
    {
        private readonly ILogger<Worker> _logger;
        private readonly string _statePath;
        private DailyState _state = new();

        public Worker(ILogger<Worker> logger, IConfiguration _)
        {
            _logger = logger;

            _statePath = Path.Combine(AppContext.BaseDirectory, "state-daily.json");
            _state = LoadState(_statePath);

            _logger.LogInformation("Worker started. LastRunDate={LastRunDate}",
                _state.LastRunDate ?? "(none)");
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var tz = GetIstanbulTimeZone();

            while (!stoppingToken.IsCancellationRequested)
            {
                var nowUtc = DateTimeOffset.UtcNow;
                var nowLocal = TimeZoneInfo.ConvertTime(nowUtc, tz);
                var todayStr = nowLocal.ToString("yyyy-MM-dd");
                var ranToday = string.Equals(_state.LastRunDate, todayStr, StringComparison.Ordinal);

                try
                {
                    // İlk çalıştırma veya bugün hiç çalışmadıysa → hemen çalıştır
                    if (!ranToday)
                    {
                        _logger.LogInformation("Daily job will run now. (prev={Prev}, today={Today})",
                            _state.LastRunDate ?? "(none)", todayStr);

                        await RunDailyJobAsync(stoppingToken);

                        _state.LastRunDate = todayStr;
                        SaveState(_statePath, _state);
                        _logger.LogInformation("Daily job finished. LastRunDate={Date}", todayStr);
                    }

                    // Sonraki hedef: yarın 00:05 (TR)
                    var nextLocal = Next00_05Tomorrow(nowLocal, tz);
                    var nextUtc = LocalToUtc(nextLocal, tz);
                    var delay = nextUtc - nowUtc;
                    if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);

                    _logger.LogInformation("Next run at {NextLocal} (TR) ~ {Delay} from now.", nextLocal, delay);
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Loop error; retry in 1 minute.");
                    try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch { break; }
                }
            }
        }

        // ===================== GÜNLÜK İŞ =====================
        private async Task RunDailyJobAsync(CancellationToken ct)
        {
            // ---- 1) Konfig + token ----
            var exeDir = AppContext.BaseDirectory;
            var cfgPath = Path.Combine(exeDir, "daily-config.json");
            if (!File.Exists(cfgPath))
            {
                _logger.LogWarning("daily-config.json bulunamadı. Kurulum sihirbazını çalıştırın.");
                return;
            }

            DailyConfig cfg;
            try
            {
                var json = await File.ReadAllTextAsync(cfgPath, ct);
                cfg = JsonSerializer.Deserialize<DailyConfig>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                      ?? new DailyConfig();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "daily-config.json okunamadı.");
                return;
            }

            if (string.IsNullOrWhiteSpace(cfg.TargetPlaylistId))
            {
                _logger.LogWarning("TargetPlaylistId boş. Kurulum sihirbazıyla playlist paylaşım linkini/ID'sini girin.");
                return;
            }

            var tokenPath = Path.Combine(exeDir, cfg.RefreshTokenFile ?? "refresh_token.txt");
            if (!File.Exists(tokenPath))
            {
                _logger.LogWarning("Refresh token dosyası bulunamadı: {Path}", tokenPath);
                return;
            }

            string refreshToken;
            try
            {
                refreshToken = (await File.ReadAllTextAsync(tokenPath, ct)).Trim();
                if (string.IsNullOrWhiteSpace(refreshToken))
                {
                    _logger.LogWarning("Refresh token boş: {Path}", tokenPath);
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Refresh token dosyası okunamadı: {Path}", tokenPath);
                return;
            }

            SpotifyClient client;
            try
            {
                client = await CreateClientAsync(refreshToken, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Spotify client oluşturulamadı (auth/refresh).");
                return;
            }

            // ---- 2) Hedef playlistte HALİHAZIRDA olanları topla -> duplicate ele
            var existingIds = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                int offset = 0;
                while (true)
                {
                    var page = await client.Playlists.GetItems(cfg.TargetPlaylistId,
                        new PlaylistGetItemsRequest { Limit = 100, Offset = offset }, ct);

                    var items = page.Items ?? new List<PlaylistTrack<IPlayableItem>>();
                    if (items.Count == 0) break;

                    foreach (var it in items)
                        if (it.Track is FullTrack ft && !string.IsNullOrEmpty(ft.Id))
                            existingIds.Add(ft.Id!);

                    offset += items.Count;
                    if (page.Next == null) break;
                }
                _logger.LogInformation("Existing in playlist: {Count}", existingIds.Count);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Playlist mevcut içerik okunamadı; duplicate eleme kısıtlı olabilir.");
            }

            // ---- 2b) Hariç tutulacak playlistler (opsiyonel)
            if (cfg.ExcludePlaylistIds != null && cfg.ExcludePlaylistIds.Count > 0)
            {
                try
                {
                    int added = 0;
                    foreach (var pid in cfg.ExcludePlaylistIds.Where(p => !string.IsNullOrWhiteSpace(p)))
                    {
                        int offset = 0;
                        while (true)
                        {
                            var page = await client.Playlists.GetItems(pid,
                                new PlaylistGetItemsRequest { Limit = 100, Offset = offset }, ct);

                            var items = page.Items ?? new List<PlaylistTrack<IPlayableItem>>();
                            if (items.Count == 0) break;

                            foreach (var it in items)
                            {
                                if (it.Track is FullTrack ft && !string.IsNullOrEmpty(ft.Id))
                                {
                                    if (existingIds.Add(ft.Id!)) added++;
                                }
                            }

                            offset += items.Count;
                            if (page.Next == null) break;
                        }
                    }
                    _logger.LogInformation("Exclude listelerinden {Count} ek kayıt hariç tutuldu.", added);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Exclude playlistleri okunurken hata.");
                }
            }

            // ---- 3) Seed’ler (recent + top artists) ----
            var seedArtists = new HashSet<string>();
            var seedTracks = new HashSet<string>();
            var recentIds = new HashSet<string>();

            try
            {
                var recent = await client.Player.GetRecentlyPlayed(new PlayerRecentlyPlayedRequest { Limit = 50 }, ct);
                foreach (var ft in recent.Items.Select(i => i.Track).OfType<FullTrack>())
                {
                    if (!string.IsNullOrEmpty(ft.Id))
                    {
                        recentIds.Add(ft.Id!);
                        if (seedTracks.Count < 3) seedTracks.Add(ft.Id!);
                    }

                    foreach (var a in ft.Artists ?? Enumerable.Empty<SimpleArtist>())
                    {
                        if (!string.IsNullOrEmpty(a.Id) && seedArtists.Count < 5)
                            seedArtists.Add(a.Id!);
                    }

                    if (seedArtists.Count + seedTracks.Count >= 5) break; // max 5 seed
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Recently Played okunamadı; seed az olabilir.");
            }

            if (seedArtists.Count + seedTracks.Count < 2)
            {
                try
                {
                    var top = await client.Personalization.GetTopArtists(new PersonalizationTopRequest { Limit = 10 }, ct);
                    foreach (var a in top.Items ?? new List<FullArtist>())
                    {
                        if (!string.IsNullOrEmpty(a.Id)) seedArtists.Add(a.Id!);
                        if (seedArtists.Count + seedTracks.Count >= 5) break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Top Artists alınamadı.");
                }
            }

            if (seedArtists.Count + seedTracks.Count == 0)
            {
                _logger.LogWarning("Seed üretilemedi; öneri yapılamıyor.");
                return;
            }

            // ---- 4) Kullanıcının kütüphanesi (Like’lanan parçalar) -> ele (scope yoksa sessiz geç)
            var libraryIds = new HashSet<string>();
            try
            {
                var pool = existingIds.Union(recentIds).Union(seedTracks).ToList();
                for (int i = 0; i < pool.Count; i += 50)
                {
                    var slice = pool.Skip(i).Take(50).ToList();
                    var flags = await client.Library.CheckTracks(new LibraryCheckTracksRequest(slice), ct);
                    for (int k = 0; k < slice.Count; k++)
                        if (flags[k]) libraryIds.Add(slice[k]);
                }
                _logger.LogInformation("User library overlaps: {Count}", libraryIds.Count);
            }
            catch (APIUnauthorizedException)
            {
                // user-library-read scope yok -> sorun değil
            }

            // ---- 5) ÖNERİ: duplicate’leri eleyerek 50’yi doldur
            var pickCount = cfg.PickCount > 0 ? cfg.PickCount : 50;
            var wanted = pickCount;
            var pickedUris = new List<string>();
            var seenIds = new HashSet<string>(existingIds.Concat(recentIds).Concat(libraryIds), StringComparer.Ordinal);

            // seed kombinasyonlarını hazırla
            var A = seedArtists.Distinct().Take(5).ToList();
            var T = seedTracks.Distinct().Take(5).ToList();

            var combos = new List<(IEnumerable<string> A, IEnumerable<string> T)>
            {
                (A.Take(3), T.Take(2)),                  // 3 artist + 2 track
                (A.Take(5), Enumerable.Empty<string>()), // sadece artist
                (Enumerable.Empty<string>(), T.Take(5))  // sadece track
            };

            foreach (var (aSeedsRaw, tSeedsRaw) in combos)
            {
                if (wanted <= 0) break;

                // toplam seed 1..5 arası olmalı
                var aSeeds = aSeedsRaw.Distinct().ToList();
                var tSeeds = tSeedsRaw.Distinct().ToList();
                var total = aSeeds.Count + tSeeds.Count;
                if (total == 0) continue;
                if (total > 5)
                {
                    aSeeds = aSeeds.Take(Math.Min(aSeeds.Count, Math.Max(0, 5 - tSeeds.Count))).ToList();
                    tSeeds = tSeeds.Take(Math.Max(0, 5 - aSeeds.Count)).ToList();
                }

                var req = new RecommendationsRequest
                {
                    Limit = Math.Min(100, wanted),
                    Market = "from_token"
                };
                foreach (var s in aSeeds) req.SeedArtists.Add(s);
                foreach (var s in tSeeds) req.SeedTracks.Add(s);

                try
                {
                    var rec = await client.Browse.GetRecommendations(req, ct);

                    var ids = rec.Tracks?
                        .OfType<SimpleTrack>()
                        .Select(x => x.Id)
                        .Where(id => !string.IsNullOrEmpty(id))
                        .Distinct()
                        .ToList() ?? new List<string>();

                    foreach (var id in ids)
                    {
                        if (seenIds.Contains(id!)) continue; // playlistte / recently’de / library’de varsa geç
                        pickedUris.Add($"spotify:track:{id}");
                        seenIds.Add(id!);
                        if (--wanted == 0) break;
                    }
                }
                catch (APIException ex)
                {
                    _logger.LogWarning(
                        "Recommendations 4xx/5xx: Status={Status} Message={Msg} Body={Body} (seedA={A}, seedT={T})",
                        ex.Response?.StatusCode, ex.Message, ex.Response?.Body,
                        string.Join(",", aSeeds), string.Join(",", tSeeds));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Recommendations çağrısı başarısız (seedA={A}, seedT={T}).",
                        string.Join(",", aSeeds), string.Join(",", tSeeds));
                }
            }

            // Hâlâ eksikse: fallback 1 → top artists → top tracks (TR)
            if (wanted > 0)
            {
                try
                {
                    var top = await client.Personalization.GetTopArtists(new PersonalizationTopRequest { Limit = 10 }, ct);
                    var artistIds = top.Items?
                        .OfType<FullArtist>()
                        .Select(a => a.Id)
                        .Where(id => !string.IsNullOrEmpty(id))
                        .Distinct()
                        .Take(5)
                        .ToList() ?? new List<string>();

                    foreach (var artistId in artistIds)
                    {
                        if (wanted <= 0) break;

                        var topTracks = await client.Artists.GetTopTracks(artistId, new ArtistsTopTracksRequest("TR"), ct);
                        foreach (var tr in topTracks.Tracks ?? new List<FullTrack>())
                        {
                            var id = tr.Id;
                            if (string.IsNullOrEmpty(id) || seenIds.Contains(id)) continue;

                            pickedUris.Add($"spotify:track:{id}");
                            seenIds.Add(id);
                            if (--wanted == 0) break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Top artists → top tracks fallback başarısız.");
                }
            }

            // Hâlâ eksikse: fallback 2 → son çalınanlardan OLMAYANlarla tamamla
            if (wanted > 0)
            {
                try
                {
                    var recent = await client.Player.GetRecentlyPlayed(new PlayerRecentlyPlayedRequest { Limit = 50 }, ct);
                    var extra = recent.Items?
                        .Select(i => i.Track).OfType<FullTrack>()
                        .Where(t => !t.IsLocal && !string.IsNullOrEmpty(t.Id))
                        .Select(t => t.Id!)
                        .Distinct()
                        .Where(id => !seenIds.Contains(id))
                        .Take(wanted)
                        .Select(id => $"spotify:track:{id}")
                        .ToList() ?? new List<string>();

                    pickedUris.AddRange(extra);
                    wanted -= extra.Count;
                }
                catch { /* boşver */ }
            }

            if (pickedUris.Count == 0)
            {
                _logger.LogWarning("Eklenebilecek uygun parça bulunamadı.");
                return;
            }

            if (pickedUris.Count > pickCount)
                pickedUris = pickedUris.Take(pickCount).ToList();

            // ---- 6) Playlist’i REPLACE ----
            try
            {
                _logger.LogInformation("Replacing playlist {PlaylistId} with {Count} recommended tracks...",
                    cfg.TargetPlaylistId, pickedUris.Count);

                await client.Playlists.ReplaceItems(cfg.TargetPlaylistId,
                    new PlaylistReplaceItemsRequest(pickedUris), ct);

                _logger.LogInformation("Playlist replaced with {Count} tracks.", pickedUris.Count);
            }
            catch (APIUnauthorizedException ex)
            {
                _logger.LogError(ex, "Yetkisiz (token scope/izin). Refresh token'ı sihirbazla yeniden alın.");
            }
            catch (APIException ex) when (ex.Response?.StatusCode == HttpStatusCode.Forbidden)
            {
                _logger.LogError(ex, "Playlist için izin yok (403 Forbidden). Sahiplik/işbirlikçi izinlerini kontrol edin.");
            }
            catch (APITooManyRequestsException ex)
            {
                _logger.LogError(ex, "429 Too Many Requests. Retry-After: {RetryAfter}s", ex.RetryAfter);
            }
            catch (APIException ex)
            {
                _logger.LogError(ex, "Spotify API hatası: {Status} {Message} Body={Body}",
                    ex.Response?.StatusCode, ex.Message, ex.Response?.Body);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Playlist replace işlemi başarısız.");
            }
        }

        // Refresh token → SpotifyClient
        private async Task<SpotifyClient> CreateClientAsync(string refreshToken, CancellationToken ct)
        {
            var clientId = Environment.GetEnvironmentVariable("Spotify__ClientId");
            var clientSecret = Environment.GetEnvironmentVariable("Spotify__ClientSecret");

            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
                throw new InvalidOperationException("Spotify ClientId/ClientSecret bulunamadı (.env).");

            if (string.IsNullOrWhiteSpace(refreshToken))
                throw new ArgumentException("Geçersiz refresh token.", nameof(refreshToken));

            var oAuth = new OAuthClient();
            var refresh = await oAuth.RequestToken(
                new AuthorizationCodeRefreshRequest(clientId, clientSecret, refreshToken),
                ct);

            var effectiveRefresh = string.IsNullOrWhiteSpace(refresh.RefreshToken)
                ? refreshToken
                : refresh.RefreshToken;

            var acToken = new AuthorizationCodeTokenResponse
            {
                AccessToken = refresh.AccessToken,
                TokenType = refresh.TokenType,
                ExpiresIn = refresh.ExpiresIn,
                RefreshToken = effectiveRefresh,
                Scope = refresh.Scope
            };

            var config = SpotifyClientConfig.CreateDefault()
                .WithAuthenticator(new AuthorizationCodeAuthenticator(clientId, clientSecret, acToken));

            _logger.LogInformation("Spotify client created with refreshed access token.");
            return new SpotifyClient(config);
        }

        // ===================== Yardımcılar =====================
        private static DailyState LoadState(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var st = JsonSerializer.Deserialize<DailyState>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (st != null) return st;
                }
            }
            catch { }
            return new DailyState();
        }

        private static void SaveState(string path, DailyState state)
        {
            try
            {
                var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
            }
            catch { }
        }

        private static TimeZoneInfo GetIstanbulTimeZone()
        {
            const string win = "Turkey Standard Time";
            const string iana = "Europe/Istanbul";
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); }
            catch
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(iana); }
                catch { return TimeZoneInfo.CreateCustomTimeZone("TRT", TimeSpan.FromHours(3), "TRT", "TRT"); }
            }
        }

        private static DateTime Next00_05Tomorrow(DateTimeOffset nowLocal, TimeZoneInfo tz)
        {
            var tomorrow = nowLocal.Date.AddDays(1);
            var target = new DateTime(tomorrow.Year, tomorrow.Month, tomorrow.Day, 0, 5, 0);
            if (tz.IsInvalidTime(target)) target = target.AddHours(1);
            else if (tz.IsAmbiguousTime(target)) target = target.AddMinutes(1);
            return target;
        }

        private static DateTimeOffset LocalToUtc(DateTime local, TimeZoneInfo tz)
        {
            var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            var utc = TimeZoneInfo.ConvertTimeToUtc(unspecified, tz);
            return new DateTimeOffset(utc, TimeSpan.Zero);
        }

        private sealed class DailyState
        {
            public string? LastRunDate { get; set; }
        }
    }
}
