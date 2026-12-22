using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FriendLan;

public sealed record InviteCode(int Version, string Kind, Guid Network, Guid Connection,
    string Prefix, byte Guest, DateTimeOffset Expires, string Sdp,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null)
{
    public const string Marker = "FL1.";
    public string HostIp => Prefix + ".1";
    public string GuestIp => Prefix + "." + Guest;

    public string Encode()
    {
        Validate();
        using var output = new MemoryStream();
        using (var zip = new BrotliStream(output, CompressionLevel.Optimal, true))
            JsonSerializer.Serialize(zip, this);
        return Marker + Convert.ToBase64String(output.ToArray());
    }

    public static InviteCode Decode(string text)
    {
        if (text.Length > 100_000) throw new FormatException("Код слишком длинный.");
        text = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        if (!text.StartsWith(Marker, StringComparison.Ordinal)) throw new FormatException("Код должен начинаться с FL1.");
        try
        {
            using var input = new MemoryStream(Convert.FromBase64String(text[Marker.Length..]));
            using var zip = new BrotliStream(input, CompressionMode.Decompress);
            using var decoded = new MemoryStream();
            var buffer = new byte[4096];
            int count;
            while ((count = zip.Read(buffer)) > 0)
            {
                if (decoded.Length + count > 65_536) throw new FormatException("Содержимое кода слишком большое.");
                decoded.Write(buffer, 0, count);
            }
            var code = JsonSerializer.Deserialize<InviteCode>(decoded.ToArray()) ?? throw new FormatException("Пустой код.");
            code.Validate();
            return code;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        { throw new FormatException("Код повреждён. Скопируйте его целиком.", ex); }
    }

    public void Validate()
    {
        if (Version != 1 || Kind is not ("offer" or "answer") || Network == Guid.Empty || Connection == Guid.Empty)
            throw new FormatException("Неподдерживаемый код подключения.");
        if (Name != null) ClientName.Normalize(Name);
        // A deliberately narrow address range prevents invitation metadata from installing arbitrary routes.
        if (Prefix is null || !Regex.IsMatch(Prefix, @"^10\.203\.(0|[1-9][0-9]?|1[0-9]{2}|2[0-4][0-9]|25[0-5])$"))
            throw new FormatException("Недопустимая виртуальная подсеть.");
        if (Guest < 2 || Guest > 254) throw new FormatException("Недопустимый IP участника.");
        if (Expires < DateTimeOffset.UtcNow || Expires > DateTimeOffset.UtcNow.AddMinutes(20))
            throw new FormatException("Код истёк или часы компьютеров не совпадают. Создайте новый код.");
        if (string.IsNullOrEmpty(Sdp) || Sdp.Length > 40_000 || !Sdp.StartsWith("v=0", StringComparison.Ordinal) ||
            !Sdp.Contains("a=fingerprint:sha-256 ", StringComparison.OrdinalIgnoreCase) || !Sdp.Contains("m=application "))
            throw new FormatException("В коде нет описания защищённого канала.");
        if (Sdp.Contains("m=audio ") || Sdp.Contains("m=video ")) throw new FormatException("Ожидается только канал данных.");
    }
}
