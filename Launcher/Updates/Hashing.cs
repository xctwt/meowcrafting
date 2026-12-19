#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Meowcrafting.Updates;

internal static class Hashing
{
    public const int Sha256HexLength = 64;

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }

    public static async Task<(string Sha256Hex, long Length)> ComputeFileSha256Async(
        string filePath,
        CancellationToken token)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            hasher.AppendData(buffer, 0, read);
            total += read;
        }

        byte[] hash = hasher.GetHashAndReset();
        return (Convert.ToHexStringLower(hash), total);
    }

    public static bool IsValidSha256Hex(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != Sha256HexLength)
        {
            return false;
        }

        foreach (char c in value)
        {
            bool isHex = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'f')
                || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    public static string NormalizeSha256Hex(string value)
    {
        if (!IsValidSha256Hex(value))
        {
            throw new InvalidDataException($"Invalid SHA-256 hex digest: '{value}'.");
        }

        return value.ToLowerInvariant();
    }
}
