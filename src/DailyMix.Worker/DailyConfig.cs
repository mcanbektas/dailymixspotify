namespace DailyMix.Worker
{
    public sealed class DailyConfig
    {
        // Hedef günlük karışımın yazılacağı playlist ID (zorunlu)
        public string TargetPlaylistId { get; set; } = string.Empty;

        // Kaç parça seçilecek
        public int PickCount { get; set; } = 50;

        // Refresh token dosya adı (EXE klasöründe)
        public string RefreshTokenFile { get; set; } = "refresh_token.txt";

        // Hariç tutulacak playlist ID'leri (bu listelerde olan parçalar eklenmez)
        public List<string> ExcludePlaylistIds { get; set; } = new();
    }
}
