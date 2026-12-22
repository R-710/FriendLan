using System.Text.RegularExpressions;

namespace FriendLan;

public static class StunServers
{
    public const string Default = "stun:stun.cloudflare.com:3478;stun:stun.l.google.com:19302";
    public static string[] Parse(string? text)
    {
        text ??= "";
        if (text.Length > 1024) throw new FormatException("Список STUN-серверов слишком длинный.");
        var servers = text.Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (servers.Length > 4) throw new FormatException("Укажите не больше четырёх STUN-серверов.");
        foreach (string server in servers)
        {
            var match = Regex.Match(server, @"^stun:(?:\[[0-9a-f:]+\]|[a-z0-9._-]+)(?::(?<port>[0-9]{1,5}))?$", RegexOptions.IgnoreCase);
            if (!match.Success || (match.Groups["port"].Success && (!int.TryParse(match.Groups["port"].Value, out int port) || port is < 1 or > 65535)))
                throw new FormatException("STUN: используйте stun:сервер:порт; несколько адресов разделяйте точкой с запятой.");
        }
        return servers.Select(s => "stun:" + s[5..]).ToArray();
    }
}
