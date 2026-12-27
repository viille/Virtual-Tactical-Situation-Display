using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace TacticalDisplay.App.Services;

/// <summary>
/// Decides who may use the tablet display. A browser on this computer needs no code. Every other device enters the
/// pairing code once and then keeps a cookie. The code is stored in its own file, outside the settings that debug
/// reports include, and it survives restarts so that a paired tablet keeps working.
/// </summary>
public sealed class WebDisplayAccess
{
    // Without characters that are easily confused on a tablet: 0/O, 1/I/L.
    private const string CodeAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
    private const int CodeLength = 8;
    private const string CookieName = "vtsd_tablet";
    private readonly string _code;
    private readonly string _cookieValue;

    public WebDisplayAccess(string code)
    {
        _code = Normalize(code);
        if (!IsValidCode(_code)) throw new ArgumentException("The pairing code is invalid.", nameof(code));
        _cookieValue = Derive("tablet-cookie");
        CommandToken = Derive("tablet-command");
    }

    /// <summary>Protects commands against requests that other web pages make through the user's browser.</summary>
    public string CommandToken { get; }

    public string DisplayCode => $"{_code[..4]}-{_code[4..]}";

    public string CookieHeader => $"{CookieName}={_cookieValue}; Path=/; Max-Age=31536000; HttpOnly; SameSite=Strict";

    public static WebDisplayAccess LoadOrCreate(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var stored = Normalize(File.ReadAllText(path));
                if (IsValidCode(stored)) return new WebDisplayAccess(stored);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DataSourceDebugLog.Warn("Web", $"Tablet pairing code could not be read | error={ex.Message}");
        }

        var access = new WebDisplayAccess(RandomNumberGenerator.GetString(CodeAlphabet, CodeLength));
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
            File.WriteAllText(path, access._code);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DataSourceDebugLog.Warn("Web", $"Tablet pairing code could not be saved; tablets must pair again after a restart | error={ex.Message}");
        }

        return access;
    }

    /// <param name="usedCode">True when the request itself carried the code and the response should set the cookie.</param>
    public bool IsAllowed(IPAddress? remoteAddress, WebDisplayRequest request, out bool usedCode)
    {
        usedCode = false;
        if (remoteAddress is not null && IsLoopback(remoteAddress) && IsLocalHostName(request.Header("Host"))) return true;
        if (HasValidCookie(request.Header("Cookie"))) return true;
        // Only on the page, where a wrong code costs a second.
        usedCode = request.IsPage && request.Query("code") is { } code && Matches(Normalize(code), _code);
        return usedCode;
    }

    public bool IsValidCommandToken(string? token) => token is not null && Matches(token, CommandToken);

    private static bool IsLoopback(IPAddress address) =>
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    /// <summary>A web page can point its own domain name at this computer; only a local name proves a local visit.</summary>
    private static bool IsLocalHostName(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || !Uri.TryCreate($"http://{host.Trim()}/", UriKind.Absolute, out var uri)) return false;
        return uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
    }

    private bool HasValidCookie(string? header) => header is not null && header
        .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Any(cookie => cookie.StartsWith(CookieName + "=", StringComparison.Ordinal) && Matches(cookie[(CookieName.Length + 1)..], _cookieValue));

    private static bool Matches(string value, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value), Encoding.UTF8.GetBytes(expected));

    private string Derive(string purpose) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(_code), Encoding.UTF8.GetBytes(purpose)));

    private static string Normalize(string value) =>
        new(value.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static bool IsValidCode(string code) => code.Length == CodeLength && code.All(CodeAlphabet.Contains);
}

/// <summary>The parts of an HTTP request that the tablet display uses.</summary>
public sealed record WebDisplayRequest(string Method, string Path, string QueryString, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public bool IsPage => Method == "GET" && Path is "/" or "/index.html";

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public bool AcceptsGzip => Header("Accept-Encoding")?.Split(',')
        .Any(value => value.Trim().Equals("gzip", StringComparison.OrdinalIgnoreCase)) == true;

    public string? Query(string name)
    {
        foreach (var part in QueryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator > 0 && part[..separator] == name) return Uri.UnescapeDataString(part[(separator + 1)..].Replace('+', ' '));
        }

        return null;
    }

    /// <summary>Returns null when the head of the request is not usable HTTP.</summary>
    public static WebDisplayRequest? Parse(string head, string body)
    {
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var target = parts[1].Split('?', 2);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var separator = line.IndexOf(':', StringComparison.Ordinal);
            if (separator > 0) headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }

        return new WebDisplayRequest(parts[0].ToUpperInvariant(), Uri.UnescapeDataString(target[0]), target.Length > 1 ? target[1] : string.Empty, headers, body);
    }
}
