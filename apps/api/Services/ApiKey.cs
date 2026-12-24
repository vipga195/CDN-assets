using System.Security.Cryptography;

// Project API keys: "cdnk_" + 64 lowercase hex chars (256 random bits). Only the SHA-256 is stored.
public static class ApiKey
{
  public const string Marker = "cdnk_";
  const int HexLength = 64;

  public static string Generate() =>
    Marker + Convert.ToHexString(RandomNumberGenerator.GetBytes(HexLength / 2)).ToLowerInvariant();

  // Stored in clear to recognise a key in a list; the remaining 224 bits stay secret.
  public static string DisplayPrefix(string key) => key[..(Marker.Length + 8)];

  // Session tokens are plain hex, so the marker alone tells the two apart.
  public static bool HasMarker(string token) => token.StartsWith(Marker, StringComparison.Ordinal);

  public static bool IsWellFormed(string token) =>
    HasMarker(token) && token.Length == Marker.Length + HexLength
    && token.AsSpan(Marker.Length).IndexOfAnyExcept("0123456789abcdef") < 0;
}

// Endpoint metadata: this route accepts an API key. Routes without it refuse keys.
public sealed class AcceptsApiKey;
