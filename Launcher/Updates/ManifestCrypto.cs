#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Meowcrafting.Updates;

internal static class ManifestCrypto
{
    public const int MaxEnvelopeBytes = 24 * 1024 * 1024;
    public const int MaxPayloadBytes = 16 * 1024 * 1024;
    public const long MaxBundleBytes = 512L * 1024 * 1024;
    public const long MaxLauncherBytes = 512L * 1024 * 1024;
    public const int ExpectedP256SignatureLength = 64;
    private const string NistP256Oid = "1.2.840.10045.3.1.7";

    private static readonly HashSet<string> AllowedLauncherRids = new(StringComparer.Ordinal)
    {
        "win-x64",
        "linux-x64",
        "osx-x64"
    };

    private static readonly byte[] DomainSeparator = Encoding.UTF8.GetBytes("Meowcrafting.PackManifest.v1\n");

    public static string ComputeKeyId(ECDsa ecdsa)
    {
        byte[] spki = ecdsa.ExportSubjectPublicKeyInfo();
        return Hashing.ComputeSha256Hex(spki);
    }

    public static void EnsureP256Curve(ECDsa ecdsa)
    {
        ECParameters parameters = ecdsa.ExportParameters(includePrivateParameters: false);
        string? oid = parameters.Curve.Oid?.Value;
        bool isP256 = ecdsa.KeySize == 256
            && (string.Equals(oid, NistP256Oid, StringComparison.Ordinal)
                || string.Equals(parameters.Curve.Oid?.FriendlyName, "ECDSA_P256", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parameters.Curve.Oid?.FriendlyName, "nistP256", StringComparison.OrdinalIgnoreCase));

        if (!isP256)
        {
            throw new InvalidDataException($"Key must use ECDSA NIST P-256 curve (got keySize={ecdsa.KeySize}, oid={oid ?? "null"}).");
        }
    }

    public static ManifestEnvelope SignManifest(PackManifest manifest, string privateKeyPem)
    {
        if (string.IsNullOrWhiteSpace(privateKeyPem))
        {
            throw new ArgumentException("Private key PEM must not be empty.", nameof(privateKeyPem));
        }

        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJson.CompactOptions);
        if (payloadBytes.Length > MaxPayloadBytes)
        {
            throw new InvalidDataException($"Serialized manifest payload exceeds {MaxPayloadBytes} bytes.");
        }

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);
        EnsureP256Curve(ecdsa);

        byte[] signingInput = BuildSigningInput(payloadBytes);
        byte[] signature = ecdsa.SignData(
            signingInput,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        if (signature.Length != ExpectedP256SignatureLength)
        {
            throw new CryptographicException($"Unexpected ECDSA P-256 signature length: {signature.Length}.");
        }

        return new ManifestEnvelope
        {
            SchemaVersion = ManifestEnvelope.CurrentSchemaVersion,
            Algorithm = ManifestEnvelope.ExpectedAlgorithm,
            KeyId = ComputeKeyId(ecdsa),
            Payload = Convert.ToBase64String(payloadBytes),
            Signature = Convert.ToBase64String(signature)
        };
    }

    public static (PackManifest Manifest, string PayloadSha256, string KeyId) VerifyAndParseEnvelope(
        ReadOnlyMemory<byte> envelopeUtf8,
        string publicKeyPem)
    {
        if (envelopeUtf8.Length == 0)
        {
            throw new InvalidDataException("Manifest envelope is empty.");
        }

        if (envelopeUtf8.Length > MaxEnvelopeBytes)
        {
            throw new InvalidDataException($"Manifest envelope exceeds maximum allowed size ({MaxEnvelopeBytes} bytes).");
        }

        if (string.IsNullOrWhiteSpace(publicKeyPem))
        {
            throw new ArgumentException("Public key PEM must not be empty.", nameof(publicKeyPem));
        }

        if (publicKeyPem.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("A private key PEM was supplied where a public key PEM is required.", nameof(publicKeyPem));
        }

        ManifestEnvelope envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ManifestEnvelope>(envelopeUtf8.Span, ManifestJson.SerializerOptions)
                ?? throw new InvalidDataException("Manifest envelope JSON deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Manifest envelope JSON is malformed: {ex.Message}", ex);
        }

        if (envelope.SchemaVersion != ManifestEnvelope.CurrentSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported manifest envelope schemaVersion: {envelope.SchemaVersion}.");
        }

        if (!string.Equals(envelope.Algorithm, ManifestEnvelope.ExpectedAlgorithm, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsupported manifest signature algorithm: '{envelope.Algorithm}'.");
        }

        if (string.IsNullOrWhiteSpace(envelope.Payload) || string.IsNullOrWhiteSpace(envelope.Signature))
        {
            throw new InvalidDataException("Manifest envelope is missing payload or signature.");
        }

        byte[] payloadBytes;
        byte[] signatureBytes;
        try
        {
            payloadBytes = Convert.FromBase64String(envelope.Payload);
            signatureBytes = Convert.FromBase64String(envelope.Signature);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("Manifest envelope payload or signature is not valid Base64.", ex);
        }

        if (payloadBytes.Length == 0 || payloadBytes.Length > MaxPayloadBytes)
        {
            throw new InvalidDataException($"Manifest payload size {payloadBytes.Length} is out of bounds.");
        }

        if (signatureBytes.Length != ExpectedP256SignatureLength)
        {
            throw new InvalidDataException($"Manifest signature length {signatureBytes.Length} is invalid for ECDSA P-256.");
        }

        using var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(publicKeyPem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new InvalidDataException($"Invalid ECDSA public key PEM: {ex.Message}", ex);
        }

        EnsureP256Curve(ecdsa);

        string expectedKeyId = ComputeKeyId(ecdsa);
        if (!string.IsNullOrWhiteSpace(envelope.KeyId)
            && !string.Equals(envelope.KeyId, expectedKeyId, StringComparison.OrdinalIgnoreCase))
        {
            throw new CryptographicException($"Manifest keyId mismatch (expected {expectedKeyId}, got {envelope.KeyId}).");
        }

        byte[] signingInput = BuildSigningInput(payloadBytes);
        bool valid = ecdsa.VerifyData(
            signingInput,
            signatureBytes,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        if (!valid)
        {
            throw new CryptographicException("Manifest signature verification failed.");
        }

        PackManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PackManifest>(payloadBytes, ManifestJson.SerializerOptions)
                ?? throw new InvalidDataException("Manifest payload JSON deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Verified manifest payload JSON is malformed: {ex.Message}", ex);
        }

        ValidateManifest(manifest);

        string payloadSha256 = Hashing.ComputeSha256Hex(payloadBytes);
        return (manifest, payloadSha256, expectedKeyId);
    }

    public static void ValidateManifest(PackManifest manifest)
    {
        if (manifest.SchemaVersion != PackManifest.CurrentSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported pack manifest schemaVersion: {manifest.SchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(manifest.PackId))
        {
            throw new InvalidDataException("Manifest packId is required.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Version))
        {
            throw new InvalidDataException("Manifest version is required.");
        }

        if (manifest.Sequence < 0)
        {
            throw new InvalidDataException($"Manifest sequence must be non-negative (got {manifest.Sequence}).");
        }

        if (manifest.Files == null)
        {
            throw new InvalidDataException("Manifest files list is missing.");
        }

        var bundlesById = new Dictionary<string, ManifestBundle>(StringComparer.OrdinalIgnoreCase);
        if (manifest.Bundles != null)
        {
            foreach (ManifestBundle bundle in manifest.Bundles)
            {
                if (bundle == null)
                {
                    throw new InvalidDataException("Manifest contains a null bundle entry.");
                }

                string bundleId = ValidateBundleId(bundle.Id);
                if (!bundlesById.TryAdd(bundleId, bundle))
                {
                    throw new InvalidDataException($"Duplicate manifest bundle id: '{bundleId}'.");
                }

                bundle.Id = bundleId;
                bundle.Sha256 = Hashing.NormalizeSha256Hex(bundle.Sha256);

                if (bundle.Size <= 0 || bundle.Size > MaxBundleBytes)
                {
                    throw new InvalidDataException($"Manifest bundle '{bundleId}' size {bundle.Size} is out of bounds (1..{MaxBundleBytes}).");
                }

                if (string.IsNullOrWhiteSpace(bundle.Url))
                {
                    throw new InvalidDataException($"Manifest bundle '{bundleId}' is missing url.");
                }
            }
        }

        var validatedPaths = new List<string>(manifest.Files.Count);
        foreach (ManifestFile file in manifest.Files)
        {
            if (file == null)
            {
                throw new InvalidDataException("Manifest contains a null file entry.");
            }

            string validatedPath = SafePaths.ValidateManifestRelativePath(file.Path);
            if (SafePaths.IsProtectedUserDataPath(validatedPath))
            {
                throw new InvalidDataException($"Manifest attempts to touch protected user-data path: '{validatedPath}'.");
            }

            file.Path = validatedPath;
            file.Sha256 = Hashing.NormalizeSha256Hex(file.Sha256);

            if (file.Size < 0)
            {
                throw new InvalidDataException($"Manifest entry '{validatedPath}' has negative size {file.Size}.");
            }

            if (!string.IsNullOrEmpty(file.Bundle))
            {
                if (!bundlesById.TryGetValue(file.Bundle, out ManifestBundle? referencedBundle))
                {
                    throw new InvalidDataException($"Manifest entry '{validatedPath}' references unknown bundle '{file.Bundle}'.");
                }

                file.Bundle = referencedBundle.Id;
            }
            else if (string.IsNullOrWhiteSpace(file.Url))
            {
                throw new InvalidDataException($"Manifest entry '{validatedPath}' is missing url.");
            }

            file.Policy = ManifestPolicies.Normalize(file.Policy);
            validatedPaths.Add(validatedPath);
        }

        SafePaths.ValidateNoPathCollisions(validatedPaths);

        if (manifest.Launcher != null)
        {
            ValidateLauncherRelease(manifest.Launcher);
        }
    }

    public static bool IsValidLauncherVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        string[] parts = version.Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        foreach (string part in parts)
        {
            if (part.Length == 0 || !AllAsciiDigits(part))
            {
                return false;
            }

            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AllAsciiDigits(string value)
    {
        foreach (char c in value)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateLauncherRelease(LauncherRelease launcher)
    {
        if (!IsValidLauncherVersion(launcher.Version))
        {
            throw new InvalidDataException($"Manifest launcher version must be MAJOR.MINOR.PATCH digits (got '{launcher.Version}').");
        }

        if (launcher.Builds == null || launcher.Builds.Count == 0)
        {
            throw new InvalidDataException("Manifest launcher section must contain at least one build.");
        }

        var seenRids = new HashSet<string>(StringComparer.Ordinal);
        foreach (LauncherBuild build in launcher.Builds)
        {
            if (build == null)
            {
                throw new InvalidDataException("Manifest launcher builds list contains a null entry.");
            }

            if (string.IsNullOrWhiteSpace(build.Rid) || !AllowedLauncherRids.Contains(build.Rid))
            {
                throw new InvalidDataException(
                    $"Manifest launcher build has unsupported rid '{build.Rid}' (allowed: win-x64, linux-x64, osx-x64).");
            }

            if (!seenRids.Add(build.Rid))
            {
                throw new InvalidDataException($"Manifest launcher builds list contains duplicate rid '{build.Rid}'.");
            }

            ValidateLauncherBuildUrl(build.Url, build.Rid);

            if (!Hashing.IsValidSha256Hex(build.Sha256))
            {
                throw new InvalidDataException(
                    $"Manifest launcher build '{build.Rid}' has invalid sha256 '{build.Sha256}' (expected 64 hex characters).");
            }

            build.Sha256 = build.Sha256.ToLowerInvariant();

            if (build.Size <= 0 || build.Size > MaxLauncherBytes)
            {
                throw new InvalidDataException(
                    $"Manifest launcher build '{build.Rid}' size {build.Size} is out of bounds (1..{MaxLauncherBytes}).");
            }
        }
    }

    private static void ValidateLauncherBuildUrl(string? url, string rid)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new InvalidDataException($"Manifest launcher build '{rid}' is missing url.");
        }

        if (url.Contains('/') || url.Contains('\\'))
        {
            throw new InvalidDataException(
                $"Manifest launcher build '{rid}' url must be a single file name without path separators: '{url}'.");
        }

        if (url.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Manifest launcher build '{rid}' url must not contain '..': '{url}'.");
        }

        if (url.Contains(':') || Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            throw new InvalidDataException(
                $"Manifest launcher build '{rid}' url must be a relative file name without a URI scheme: '{url}'.");
        }

        try
        {
            SafePaths.ValidateManifestRelativePath(url);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"Manifest launcher build '{rid}' has invalid url '{url}': {ex.Message}", ex);
        }
    }

    private static string ValidateBundleId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
        {
            throw new InvalidDataException("Manifest bundle id is required.");
        }

        if (rawId.Length > 128)
        {
            throw new InvalidDataException($"Manifest bundle id exceeds maximum length: '{rawId}'.");
        }

        if (rawId.Contains('/') || rawId.Contains('\\'))
        {
            throw new InvalidDataException($"Manifest bundle id must not contain path separators: '{rawId}'.");
        }

        return SafePaths.ValidateManifestRelativePath(rawId);
    }

    private static byte[] BuildSigningInput(byte[] payloadBytes)
    {
        byte[] input = new byte[DomainSeparator.Length + payloadBytes.Length];
        Buffer.BlockCopy(DomainSeparator, 0, input, 0, DomainSeparator.Length);
        Buffer.BlockCopy(payloadBytes, 0, input, DomainSeparator.Length, payloadBytes.Length);
        return input;
    }
}
