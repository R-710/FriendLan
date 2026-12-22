using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FriendLan;

public static class ClientName
{
    public const string Default = "Игрок";
    public const string Unknown = "Участник";
    public const int MaxLength = 32;

    public static string Normalize(string? name)
    {
        string normalized;
        try { normalized = (name ?? "").Trim().Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { throw new FormatException("Имя содержит некорректные символы."); }
        if (normalized.Length is < 1 or > MaxLength)
            throw new FormatException($"Введите имя длиной от 1 до {MaxLength} символов.");
        if (normalized.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            throw new FormatException("В имени нельзя использовать управляющие или скрытые символы.");
        return normalized;
    }

    public static string FromOptional(string? name) => name == null ? Unknown : Normalize(name);
}

public static class ClientPreferences
{
    private sealed record Preferences(string Name);
    public static string LoadName(string file)
    {
        try
        {
            if (!File.Exists(file)) return ClientName.Default;
            var data = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(file));
            return data == null ? ClientName.Default : ClientName.Normalize(data.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
        { return ClientName.Default; }
    }

    public static void SaveName(string file, string name)
    {
        var normalized = ClientName.Normalize(name);
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Preferences(normalized)));
            File.Move(temporary, file, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
