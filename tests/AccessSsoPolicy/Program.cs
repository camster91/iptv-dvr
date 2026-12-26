using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dvr.Host;

internal static class Program
{
    private const long Now = 1_800_000_000;
    private const string Issuer = "https://synthetic.invalid";
    private const string Audience = "synthetic-audience";
    private const string Email = "fixture@example.invalid";
    private const string Header = "{\"alg\":\"RS256\",\"kid\":\"fixture\"}";

    private static int Main()
    {
        try
        {
            using var rsa = RSA.Create(2048);
            var publicKey = rsa.ExportParameters(false);
            string Jwk(string metadata) =>
                "{\"kty\":\"RSA\",\"kid\":\"fixture\",\"n\":" + JsonSerializer.Serialize(Encode(publicKey.Modulus!)) +
                ",\"e\":" + JsonSerializer.Serialize(Encode(publicKey.Exponent!)) + metadata + "}";
            static string Set(params string[] entries) => "{\"keys\":[" + string.Join(",", entries) + "]}";
            var key = Jwk(",\"alg\":\"RS256\",\"use\":\"sig\",\"key_ops\":[\"verify\"]");
            var jwks = Set(key);
            var payload = Payload();
            var valid = Sign(rsa, Header, payload);
            var cases = new List<(string Name, string? Token, string Jwks, bool Expected)>();
            void Add(string name, string? token, bool expected, string? keys = null) =>
                cases.Add((name, token, keys ?? jwks, expected));
            void Signed(string name, string body, bool expected) => Add(name, Sign(rsa, Header, body), expected);

            Add("valid-rs256-aud-string", valid, true);
            Signed("valid-aud-all-string-array", Payload(aud: "[\"other\",\"synthetic-audience\"]"), true);
            Signed("aud-mixed-array-rejected", Payload(aud: "[\"synthetic-audience\",7]"), false);
            Add("optional-use-absent", valid, true, Set(Jwk(",\"alg\":\"RS256\",\"key_ops\":[\"verify\"]")));
            Add("optional-key-ops-absent", valid, true, Set(Jwk(",\"alg\":\"RS256\",\"use\":\"sig\"")));
            Add("optional-use-and-key-ops-absent", valid, true, Set(Jwk(",\"alg\":\"RS256\"")));

            var parts = valid.Split('.');
            var signature = rsa.SignData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            signature[0] ^= 1;
            Add("tampered-signature", parts[0] + "." + parts[1] + "." + Encode(signature), false);
            Add("unknown-kid", Sign(rsa, "{\"alg\":\"RS256\",\"kid\":\"unknown\"}", payload), false);
            Signed("wrong-issuer", Payload(issuer: "https://other.invalid"), false);
            Signed("wrong-audience", Payload(aud: "\"other\""), false);
            Signed("wrong-email", Payload(email: "other@example.invalid"), false);
            Signed("exp-at-skew-boundary", Payload(exp: Now - 60), false);
            Signed("exp-before-skew-boundary", Payload(exp: Now - 61), false);
            Signed("exp-inside-skew", Payload(exp: Now - 59), true);
            Signed("nbf-at-skew-boundary", Payload(nbf: Now + 60), true);
            Signed("nbf-beyond-skew", Payload(nbf: Now + 61), false);
            Add("alg-none", Encode(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"kid\":\"fixture\"}")) + "." + parts[1] + ".", false);
            Add("alg-hs256", Sign(rsa, "{\"alg\":\"HS256\",\"kid\":\"fixture\"}", payload), false);
            Add("duplicate-header-member", Sign(rsa, "{\"alg\":\"RS256\",\"kid\":\"fixture\",\"kid\":\"fixture\"}", payload), false);
            Signed("duplicate-payload-member", "{\"iss\":\"https://synthetic.invalid\"," + payload[1..], false);
            // These invalid JSON bytes are signed, so signature rejection cannot mask JSON parsing policy.
            Signed("malformed-payload-json", "{\"iss\":", false);
            Add("malformed-header-json", Sign(rsa, "{\"alg\":", payload), false);
            Add("malformed-jwks-json", valid, false, "{\"keys\":[");
            Add("malformed-header-base64url", "!invalid." + parts[1] + "." + parts[2], false);
            Add("malformed-payload-base64url", SignEncoded(rsa, parts[0], "!invalid"), false);
            Add("malformed-signature-base64url", parts[0] + "." + parts[1] + ".!invalid", false);
            Add("null-token", null, false);
            Add("duplicate-jwk-kid", valid, false, Set(key, key));
            Add("jwk-use-enc", valid, false, Set(Jwk(",\"alg\":\"RS256\",\"use\":\"enc\",\"key_ops\":[\"verify\"]")));
            Add("jwk-key-ops-excludes-verify", valid, false, Set(Jwk(",\"alg\":\"RS256\",\"use\":\"sig\",\"key_ops\":[\"sign\"]")));
            Add("jwk-incompatible-alg", valid, false, Set(Jwk(",\"alg\":\"RS512\",\"use\":\"sig\",\"key_ops\":[\"verify\"]")));

            // Additional policy probes; the original cases above remain unchanged.
            const long maxUnixSeconds = 253402300799;
            var nowOverrides = new Dictionary<string, long>(StringComparer.Ordinal);
            static void Guard(bool condition, string message)
            {
                if (!condition) throw new InvalidOperationException(message);
            }
            static string Extra(string json, string members) => json[..^1] + "," + members + "}";
            string WithKid(string json, string id) => json.Replace("\"kid\":\"fixture\"", "\"kid\":" + JsonSerializer.Serialize(id));
            string WithParameter(string name, string original, string replacement) =>
                key.Replace("\"" + name + "\":" + JsonSerializer.Serialize(original),
                    "\"" + name + "\":" + JsonSerializer.Serialize(replacement));
            void At(string name, string body, long now, bool expected)
            {
                Signed(name, body, expected);
                nowOverrides.Add(name, now);
            }

            foreach (var length in new[] { 128, 129 })
            {
                var id = new string('k', length);
                Add($"matched-kid-{length}", Sign(rsa, WithKid(Header, id), payload), length == 128, Set(WithKid(key, id)));
                Add($"unrelated-jwk-kid-{length}", valid, length == 128, Set(key, WithKid(key, id)));
            }
            foreach (var count in new[] { 32, 33 })
            {
                var entries = new string[count];
                entries[0] = key;
                var identifiers = new HashSet<string>(StringComparer.Ordinal) { "fixture" };
                for (var i = 1; i < count; i++)
                {
                    var id = "unrelated-" + i.ToString(CultureInfo.InvariantCulture);
                    Guard(identifiers.Add(id), "keyset identifiers must be unique");
                    entries[i] = WithKid(key, id);
                }
                Guard(identifiers.Count == count, "keyset fixture count");
                Add($"keyset-{count}-unique", valid, count == 32, Set(entries));
            }

            string SizedToken(int target)
            {
                var signatureLength = Encode(rsa.SignData(Array.Empty<byte>(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)).Length;
                for (var headerSpaces = 0; headerSpaces < 6; headerSpaces++)
                {
                    var encodedHeader = Encode(Encoding.UTF8.GetBytes(Header + new string(' ', headerSpaces)));
                    for (var payloadSpaces = 0; payloadSpaces <= target; payloadSpaces++)
                    {
                        var encodedPayload = Encode(Encoding.UTF8.GetBytes(payload + new string(' ', payloadSpaces)));
                        if (encodedHeader.Length + encodedPayload.Length + signatureLength + 2 != target) continue;
                        var token = SignEncoded(rsa, encodedHeader, encodedPayload);
                        Guard(token.Length == target && Encoding.ASCII.GetByteCount(token) == target,
                            "compact token fixture size");
                        foreach (var c in token) Guard(c <= 127, "compact token fixture must be ASCII");
                        return token;
                    }
                }
                throw new InvalidOperationException("Cannot construct compact token fixture");
            }
            Add("compact-8192-bytes", SizedToken(8192), true);
            Add("compact-8193-bytes", SizedToken(8193), false);
            foreach (var size in new[] { 65536, 65537 })
            {
                var padded = jwks + new string(' ', size - Encoding.UTF8.GetByteCount(jwks));
                Guard(Encoding.UTF8.GetByteCount(padded) == size, "ASCII JWKS fixture size");
                Add($"jwks-{size}-utf8-bytes", valid, size == 65536, padded);
            }
            var multibyteJwks = Extra(jwks, "\"ignored\":\"" + new string('\u00e9', 32000) + "\"");
            multibyteJwks += new string(' ', 65537 - Encoding.UTF8.GetByteCount(multibyteJwks));
            Guard(multibyteJwks.Length < 65536 && Encoding.UTF8.GetByteCount(multibyteJwks) == 65537,
                "multibyte JWKS must exceed only the byte bound");
            Add("jwks-multibyte-65537-bytes-under-char-limit", valid, false, multibyteJwks);

            foreach (var probe in new (string Name, string Escaped, bool Expected)[]
            {
                ("pair", "\\uD83D\\uDE00", true),
                ("lone-high", "\\uD83D", false),
                ("lone-low", "\\uDE00", false),
                ("high-then-nonlow", "\\uD83D\\u0041", false)
            })
            {
                var member = "\"ignored\":\"" + probe.Escaped + "\"";
                Add("header-escaped-surrogate-" + probe.Name, Sign(rsa, Extra(Header, member), payload), probe.Expected);
                Signed("payload-escaped-surrogate-" + probe.Name, Extra(payload, member), probe.Expected);
                Add("jwks-escaped-surrogate-" + probe.Name, valid, probe.Expected, Extra(jwks, member));
            }
            foreach (var probe in new (string Name, byte[] Bytes)[]
            {
                ("continuation", new byte[] { 0x80 }),
                ("overlong", new byte[] { 0xC0, 0xAF }),
                ("surrogate", new byte[] { 0xED, 0xA0, 0x80 })
            })
            {
                Add("header-raw-utf8-" + probe.Name,
                    SignEncoded(rsa, Encode(RawIgnored(Header, probe.Bytes)), parts[1]), false);
                Add("payload-raw-utf8-" + probe.Name,
                    SignEncoded(rsa, parts[0], Encode(RawIgnored(payload, probe.Bytes))), false);
            }
            Add("jwks-raw-utf16-lone-high", valid, false, Extra(jwks, "\"ignored\":\"" + '\uD800' + "\""));
            Add("jwks-raw-utf16-lone-low", valid, false, Extra(jwks, "\"ignored\":\"" + '\uDC00' + "\""));

            foreach (var alias in new[] { false, true })
            {
                var suffix = alias ? "escaped-alias" : "literal";
                var duplicate = "\"x\":1,\"" + (alias ? "\\u0078" : "x") + "\":2";
                Add("header-duplicate-decoded-" + suffix, Sign(rsa, Extra(Header, duplicate), payload), false);
                Signed("payload-duplicate-decoded-" + suffix, Extra(payload, duplicate), false);
                Add("jwks-root-duplicate-decoded-" + suffix, valid, false, Extra(jwks, duplicate));
                Add("selected-jwk-duplicate-decoded-" + suffix, valid, false, Set(Extra(key, duplicate)));
                var nested = "\"ignored\":[{\"deeper\":{" + duplicate + "}}]";
                Add("header-nested-duplicate-" + suffix, Sign(rsa, Extra(Header, nested), payload), false);
                Signed("payload-nested-duplicate-" + suffix, Extra(payload, nested), false);
                Add("jwks-nested-duplicate-" + suffix, valid, false, Extra(jwks, nested));
                Add("selected-jwk-nested-duplicate-" + suffix, valid, false, Set(Extra(key, nested)));
            }
            foreach (var critical in new[] { "[]", "null", "[\"ignored\"]" })
                Add("crit-rejected-" + critical, Sign(rsa, Extra(Header, "\"crit\":" + critical), payload), false);
            foreach (var operations in new[] { "\"verify\"", "null", "{}", "7", "[7]", "[\"verify\",7]", "[]", "[\"verify\",\"sign\"]", "[\"verify\",\"verify\"]" })
                Add("key-ops-malformed-" + operations, valid, false, Set(Jwk(",\"key_ops\":" + operations)));

            using (var smallRsa = RSA.Create(1024))
            {
                var smallPublic = smallRsa.ExportParameters(false);
                var smallToken = Sign(smallRsa, Header, payload);
                var smallParts = smallToken.Split('.');
                Guard(smallPublic.Modulus!.Length == 128 && smallRsa.VerifyData(
                    Encoding.ASCII.GetBytes(smallParts[0] + "." + smallParts[1]), DecodeFixture(smallParts[2]),
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), "RSA1024 fixture signature");
                var smallKey = "{\"kty\":\"RSA\",\"kid\":\"fixture\",\"n\":" + JsonSerializer.Serialize(Encode(smallPublic.Modulus!)) +
                    ",\"e\":" + JsonSerializer.Serialize(Encode(smallPublic.Exponent!)) + "}";
                Add("rsa1024-legitimately-signed-rejected", smallToken, false, Set(smallKey));
            }

            Signed("iat-absent-positive", payload, true);
            Signed("iat-now-plus-60", Extra(payload, "\"iat\":" + (Now + 60).ToString(CultureInfo.InvariantCulture)), true);
            Signed("iat-now-plus-61", Extra(payload, "\"iat\":" + (Now + 61).ToString(CultureInfo.InvariantCulture)), false);
            Signed("iat-zero", Extra(payload, "\"iat\":0"), true);
            foreach (var date in new[] { "\"0\"", "null", "true", "0.5", "0e0", "-1", "253402300800", "9223372036854775808" })
                Signed("iat-invalid-" + date, Extra(payload, "\"iat\":" + date), false);
            var rangePayload = Payload(exp: maxUnixSeconds, nbf: maxUnixSeconds - 1);
            At("iat-max-range-positive", Extra(rangePayload, "\"iat\":253402300799"), maxUnixSeconds, true);
            At("iat-max-plus-one-range-rejected-within-skew", Extra(rangePayload, "\"iat\":253402300800"), maxUnixSeconds, false);

            Add("header-base64url-padding", SignEncoded(rsa, parts[0] + "=", parts[1]), false);
            Add("payload-base64url-padding", SignEncoded(rsa, parts[0], parts[1] + "="), false);
            Add("signature-base64url-padding", valid + "=", false);
            var modulusText = Encode(publicKey.Modulus!);
            var exponentText = Encode(publicKey.Exponent!);
            Add("jwk-n-base64url-padding", valid, false, Set(WithParameter("n", modulusText, modulusText + "=")));
            Add("jwk-e-base64url-padding", valid, false, Set(WithParameter("e", exponentText, exponentText + "=")));
            var spareHeader = SpareJsonSegment(Header);
            var sparePayload = SpareJsonSegment(payload);
            Add("header-spare-bits-canonical-control", SignEncoded(rsa, spareHeader, parts[1]), true);
            Add("payload-spare-bits-canonical-control", SignEncoded(rsa, parts[0], sparePayload), true);
            Add("header-base64url-unused-bit-alias", SignEncoded(rsa, UnusedBitAlias(spareHeader), parts[1]), false);
            Add("payload-base64url-unused-bit-alias", SignEncoded(rsa, parts[0], UnusedBitAlias(sparePayload)), false);
            Add("signature-base64url-unused-bit-alias", parts[0] + "." + parts[1] + "." + UnusedBitAlias(parts[2]), false);
            Add("jwk-n-base64url-unused-bit-alias", valid, false, Set(WithParameter("n", modulusText, UnusedBitAlias(modulusText))));
            Guard(exponentText == "AQAB" && exponentText.Length % 4 == 0, "standard exponent has no unused bits");

            var failed = 0;
            foreach (var item in cases)
            {
                try
                {
                    var validationNow = nowOverrides.TryGetValue(item.Name, out var overrideNow) ? overrideNow : Now;
                    var actual = AccessJwtPolicy.Validate(item.Token, item.Jwks, Issuer, Audience, Email, validationNow);
                    if (actual == item.Expected)
                        Console.WriteLine($"PASS {item.Name}");
                    else
                    {
                        failed++;
                        Console.WriteLine($"FAIL {item.Name}: expected={item.Expected} actual={actual}");
                    }
                }
                catch (Exception)
                {
                    failed++;
                    Console.WriteLine($"FAIL {item.Name}: validator-threw");
                }
            }
            Console.WriteLine($"RESULT total={cases.Count} passed={cases.Count - failed} failed={failed}");
            return failed == 0 ? 0 : 1;
        }
        catch (Exception)
        {
            Console.WriteLine("FAIL fixture-setup: setup-failed");
            Console.WriteLine("RESULT total=1 passed=0 failed=1");
            return 1;
        }
    }

    private static string Payload(string issuer = Issuer, string aud = "\"synthetic-audience\"", string email = Email, long exp = Now + 300, long nbf = Now - 1) =>
        "{\"iss\":" + JsonSerializer.Serialize(issuer) + ",\"aud\":" + aud +
        ",\"email\":" + JsonSerializer.Serialize(email) + ",\"exp\":" + exp.ToString(CultureInfo.InvariantCulture) +
        ",\"nbf\":" + nbf.ToString(CultureInfo.InvariantCulture) + "}";

    private static string Sign(RSA rsa, string header, string payload) =>
        SignEncoded(rsa, Encode(Encoding.UTF8.GetBytes(header)), Encode(Encoding.UTF8.GetBytes(payload)));

    private static string SignEncoded(RSA rsa, string header, string payload)
    {
        var input = header + "." + payload;
        return input + "." + Encode(rsa.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static byte[] RawIgnored(string json, byte[] invalidUtf8)
    {
        var prefix = Encoding.UTF8.GetBytes(json[..^1] + ",\"ignored\":\"");
        var suffix = Encoding.ASCII.GetBytes("\"}");
        var result = new byte[prefix.Length + invalidUtf8.Length + suffix.Length];
        Buffer.BlockCopy(prefix, 0, result, 0, prefix.Length);
        Buffer.BlockCopy(invalidUtf8, 0, result, prefix.Length, invalidUtf8.Length);
        Buffer.BlockCopy(suffix, 0, result, prefix.Length + invalidUtf8.Length, suffix.Length);
        // Guard the raw fixture without passing it through replacement-fallback decoding.
        try
        {
            _ = new UTF8Encoding(false, true).GetString(result);
        }
        catch (DecoderFallbackException)
        {
            return result;
        }
        throw new InvalidOperationException("Expected malformed raw UTF8 fixture");
    }

    private static byte[] DecodeFixture(string segment) => Convert.FromBase64String(
        segment.Replace('-', '+').Replace('_', '/') + new string('=', (4 - segment.Length % 4) % 4));

    private static string SpareJsonSegment(string json)
    {
        for (var spaces = 0; spaces < 3; spaces++)
        {
            var segment = Encode(Encoding.UTF8.GetBytes(json + new string(' ', spaces)));
            if (segment.Length % 4 is 2 or 3) return segment;
        }
        throw new InvalidOperationException("Expected JSON segment with unused bits");
    }

    private static string UnusedBitAlias(string canonical)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var remainder = canonical.Length % 4;
        if (remainder is not (2 or 3) || Encode(DecodeFixture(canonical)) != canonical)
            throw new InvalidOperationException("Alias requires canonical segment with unused bits");
        var index = alphabet.IndexOf(canonical[^1]);
        var unusedMask = remainder == 2 ? 15 : 3;
        if (index < 0 || (index & unusedMask) != 0)
            throw new InvalidOperationException("Canonical unused bits must be zero");
        var alias = canonical[..^1] + alphabet[index | 1];
        var originalBytes = DecodeFixture(canonical);
        var aliasBytes = DecodeFixture(alias);
        if (alias == canonical || alias.Length != canonical.Length || originalBytes.Length != aliasBytes.Length)
            throw new InvalidOperationException("Alias fixture shape");
        for (var i = 0; i < originalBytes.Length; i++)
            if (originalBytes[i] != aliasBytes[i]) throw new InvalidOperationException("Alias must preserve decoded bytes");
        return alias;
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
