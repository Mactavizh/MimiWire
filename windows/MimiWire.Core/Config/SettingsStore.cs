using System.Text.Json;
using System.Text.Json.Serialization;

namespace MimiWire.Core.Config;

internal sealed class SettingsStore(string? path, bool ephemeral)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private readonly string _path = Path.GetFullPath(path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MimiWire", "settings.json"));

    internal bool IsEphemeral => ephemeral;

    internal AudioSettings Load()
    {
        if (ephemeral || !File.Exists(_path))
            return new();
        try
        {
            var settings = JsonSerializer.Deserialize<AudioSettings>(File.ReadAllBytes(_path), Json) ??
                throw new JsonException("The settings file is empty.");
            AudioPresets.Validate(settings);
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return new();
        }
    }

    internal void Save(AudioSettings settings)
    {
        if (ephemeral)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, settings, Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
