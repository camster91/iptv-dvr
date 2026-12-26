using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dvr.Host;

internal static class AccessJwtPolicy
{
    private const long MaxUnixSeconds = 253402300799;

    internal static bool Validate(string? token, string jwksJson, string issuer, string audience, string email, long nowUnixSeconds)
    {
        try
        {
            if (token is null || token.Length is < 1 or > 8192 ||
                jwksJson is null || jwksJson.Length is < 1 or > 65536 ||
                string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience) ||
                string.IsNullOrWhiteSpace(email) || nowUnixSeconds < 0 || nowUnixSeconds > MaxUnixSeconds)
                return false;
            foreach (char c in token)
                if (c > 127) return false;

            var utf8 = new UTF8Encoding(false, true);
            if (utf8.GetByteCount(jwksJson) > 65536) return false;
            var parts = token.Split('.');
            if (parts.Length != 3) return false;
            var headerBytes = Decode(parts[0], 8192);
            var payloadBytes = Decode(parts[1], 8192);
            var signature = Decode(parts[2], 683);
            using var headerDocument = Parse(headerBytes, utf8);
            using var payloadDocument = Parse(payloadBytes, utf8);
            using var keysDocument = Parse(utf8.GetBytes(jwksJson), utf8);
            var header = headerDocument.RootElement;
            var payload = payloadDocument.RootElement;
            var root = keysDocument.RootElement;
            if (header.ValueKind != JsonValueKind.Object || payload.ValueKind != JsonValueKind.Object ||
                root.ValueKind != JsonValueKind.Object || header.TryGetProperty("crit", out _) ||
                !Text(header, "alg", out var algorithm) || algorithm != "RS256" ||
                !Text(header, "kid", out var kid) || kid.Length > 128 ||
                !root.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array ||
                keys.GetArrayLength() > 32)
                return false;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            JsonElement selected = default;
            bool found = false;
            foreach (var entry in keys.EnumerateArray())
            {
                // Non-object entries and entries without an identifier cannot be selected.
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("kid", out var idElement)) continue;
                if (idElement.ValueKind != JsonValueKind.String) return false;
                var id = idElement.GetString()!;
                if (id.Length is < 1 or > 128 || !seen.Add(id)) return false;
                if (!string.Equals(id, kid, StringComparison.Ordinal)) continue;
                selected = entry;
                found = true;
            }
            if (!found || !Text(selected, "kty", out var type) || type != "RSA" ||
                !OptionalText(selected, "alg", "RS256") || !OptionalText(selected, "use", "sig") ||
                !VerificationOperations(selected) || !Text(selected, "n", out var n) ||
                !Text(selected, "e", out var e)) return false;

            // Bound encoded sizes before allocating or importing RSA parameters.
            if (n.Length is < 342 or > 683 || e.Length is < 2 or > 6) return false;
            var modulus = Decode(n, 683);
            var exponent = Decode(e, 6);
            if (modulus.Length is < 256 or > 512 || modulus[0] == 0 ||
                (modulus[modulus.Length - 1] & 1) == 0 ||
                exponent.Length is < 1 or > 4 || exponent[0] == 0) return false;
            int bits = (modulus.Length - 1) * 8;
            for (int top = modulus[0]; top != 0; top >>= 1) bits++;
            if (bits is < 2048 or > 4096 || signature.Length != modulus.Length) return false;
            uint exponentValue = 0;
            foreach (byte b in exponent) exponentValue = (exponentValue << 8) | b;
            if (exponentValue < 3 || (exponentValue & 1) == 0) return false;

            if (!Text(payload, "iss", out var tokenIssuer) ||
                !string.Equals(tokenIssuer, issuer, StringComparison.Ordinal) ||
                !Text(payload, "email", out var tokenEmail) ||
                !string.Equals(tokenEmail, email, StringComparison.OrdinalIgnoreCase) ||
                !Audience(payload, audience) || !NumericDate(payload, "exp", out var exp) ||
                exp <= nowUnixSeconds - 60) return false;
            foreach (var name in new[] { "nbf", "iat" })
                if (payload.TryGetProperty(name, out _) &&
                    (!NumericDate(payload, name, out var date) || date > nowUnixSeconds + 60)) return false;

            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = exponent });
            return rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException or CryptographicException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    private static byte[] Decode(string value, int maxLength)
    {
        if (value.Length == 0 || value.Length > maxLength || value.Length % 4 == 1) throw new FormatException();
        foreach (char c in value)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
                throw new FormatException();
        var result = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
        if (!string.Equals(Convert.ToBase64String(result).TrimEnd('=').Replace('+', '-').Replace('/', '_'), value, StringComparison.Ordinal))
            throw new FormatException();
        return result;
    }

    private static JsonDocument Parse(byte[] bytes, UTF8Encoding utf8)
    {
        // Strict decoding checks every byte, including otherwise unused JSON values.
        var text = utf8.GetString(bytes);
        ValidateEscapedUnicode(text);
        var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 32
        });
        try
        {
            ValidateTree(document.RootElement);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static void ValidateEscapedUnicode(string text)
    {
        bool inString = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"') { inString = !inString; continue; }
            if (!inString || c != '\\') continue;
            if (++i >= text.Length) throw new FormatException();
            if (text[i] != 'u') continue;
            int code = HexUnit(text, i + 1);
            i += 4;
            if (code is >= 0xDC00 and <= 0xDFFF) throw new FormatException();
            if (code is < 0xD800 or > 0xDBFF) continue;
            if (i + 6 >= text.Length || text[i + 1] != '\\' || text[i + 2] != 'u') throw new FormatException();
            int low = HexUnit(text, i + 3);
            if (low is < 0xDC00 or > 0xDFFF) throw new FormatException();
            i += 6;
        }
    }

    private static int HexUnit(string text, int start)
    {
        if (start > text.Length - 4) throw new FormatException();
        int value = 0;
        for (int i = start; i < start + 4; i++)
        {
            char c = text[i];
            int digit = c is >= '0' and <= '9' ? c - '0' :
                c is >= 'a' and <= 'f' ? c - 'a' + 10 :
                c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
            if (digit < 0) throw new FormatException();
            value = (value << 4) | digit;
        }
        return value;
    }

    private static void ValidateTree(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new FormatException();
                ValidateTree(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) ValidateTree(item);
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            _ = element.GetString();
        }
    }

    private static bool Text(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString()!;
        return value.Length != 0;
    }

    private static bool OptionalText(JsonElement element, string name, string expected) =>
        !element.TryGetProperty(name, out _) ||
        (Text(element, name, out var value) && string.Equals(value, expected, StringComparison.Ordinal));

    private static bool VerificationOperations(JsonElement entry)
    {
        if (!entry.TryGetProperty("key_ops", out var operations)) return true;
        if (operations.ValueKind != JsonValueKind.Array || operations.GetArrayLength() != 1) return false;
        foreach (var operation in operations.EnumerateArray())
            if (operation.ValueKind != JsonValueKind.String || operation.GetString() != "verify") return false;
        return true;
    }

    private static bool Audience(JsonElement payload, string expected)
    {
        if (!payload.TryGetProperty("aud", out var claim)) return false;
        if (claim.ValueKind == JsonValueKind.String)
            return string.Equals(claim.GetString(), expected, StringComparison.Ordinal);
        if (claim.ValueKind != JsonValueKind.Array || claim.GetArrayLength() == 0) return false;
        bool matches = false;
        foreach (var item in claim.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return false;
            var value = item.GetString()!;
            if (value.Length == 0) return false;
            if (string.Equals(value, expected, StringComparison.Ordinal)) matches = true;
        }
        return matches;
    }

    private static bool NumericDate(JsonElement payload, string name, out long value)
    {
        // Deliberately accept only JSON integer syntax and UNIX seconds in years 1970..9999.
        value = 0;
        if (!payload.TryGetProperty(name, out var claim) || claim.ValueKind != JsonValueKind.Number) return false;
        var raw = claim.GetRawText();
        foreach (char c in raw)
            if (!(c is >= '0' and <= '9') && c != '-') return false;
        return claim.TryGetInt64(out value) && value >= 0 && value <= MaxUnixSeconds;
    }
}
