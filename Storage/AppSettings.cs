using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MeetingMinutesAssistant;

internal sealed record AppSettings(string ApiKey, string DocumentDirectory, string? MeetingSoftwarePath = null,
    bool SaveRecording = false, bool LiveSummaryEnabled = true)
{
    // Keep the JSON key used by existing installations.
    private sealed record SettingsFile(string? ProtectedApiKey, string DocumentDirectory,
        [property: JsonPropertyName("tencentMeetingPath")] string? MeetingSoftwarePath = null,
        bool SaveRecording = false, bool? LiveSummaryEnabled = null);

    public static string LocalDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeetingMinutesAssistant");

    public static string DefaultDocuments { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "会议纪要");

    private static string FilePath => Path.Combine(LocalDirectory, "settings.json");

    public static bool IsExecutablePath(string path) => Path.IsPathFullyQualified(path)
        && string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)
        && File.Exists(path);

    public static AppSettings Load(out string? warning)
    {
        warning = null;
        if (!File.Exists(FilePath))
            return new AppSettings("", DefaultDocuments);

        SettingsFile? settings;
        try
        {
            settings = LocalFiles.ReadJson<SettingsFile>(FilePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            warning = "配置文件无法读取。请在设置中重新保存 API Key 和纪要目录。";
            return new AppSettings("", DefaultDocuments);
        }

        var directory = settings?.DocumentDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            directory = DefaultDocuments;

        var preferences = new AppSettings("", directory, settings?.MeetingSoftwarePath,
            settings?.SaveRecording ?? false, settings?.LiveSummaryEnabled ?? true);
        if (string.IsNullOrEmpty(settings?.ProtectedApiKey))
            return preferences;

        try
        {
            var key = ProtectedData.Unprotect(
                Convert.FromBase64String(settings.ProtectedApiKey), null, DataProtectionScope.CurrentUser);
            try { return preferences with { ApiKey = Encoding.UTF8.GetString(key) }; }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            warning = "本机无法读取已保存的 API Key。请在设置中重新填写。";
            return preferences;
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(DocumentDirectory);
        string? protectedKey = null;
        if (!string.IsNullOrEmpty(ApiKey))
        {
            var key = Encoding.UTF8.GetBytes(ApiKey);
            try
            {
                protectedKey = Convert.ToBase64String(
                    ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }

        LocalFiles.WriteJson(FilePath, new SettingsFile(protectedKey, DocumentDirectory, MeetingSoftwarePath,
            SaveRecording, LiveSummaryEnabled));
    }
}
