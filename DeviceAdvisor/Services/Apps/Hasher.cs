using System.Buffers;
using System.IO;
using System.IO.Hashing;
using System.Security.Cryptography;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// The duplicate finder's funnel. Files of the same size are compared first by a cheap sample — the first and last
/// 64 KB hashed with XxHash128 — and only the survivors are read end to end. A full-stream comparison uses
/// XxHash128 as well, with SHA-256 offered for anyone who would rather have a cryptographic digest.
/// </summary>
public static class Hasher
{
    public const int SampleBytes = 64 * 1024;

    /// <summary>
    /// Hashes the first and last 64 KB together with the file's length. Files shorter than 128 KB are read whole,
    /// which makes the sample exact for them.
    /// </summary>
    public static string Sample(string path, long size, CancellationToken ct)
    {
        var hash = new XxHash128();
        Span<byte> lengthBytes = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(lengthBytes, size);
        hash.Append(lengthBytes);

        var buffer = ArrayPool<byte>.Shared.Rent(SampleBytes);
        try
        {
            using var stream = Open(path);
            // The size came from a listing that can be out of date; a file that is not that size is not that file.
            if (stream.Length != size) throw new IOException($"it is {stream.Length:N0} bytes on disk, not the {size:N0} listed");
            if (size <= SampleBytes * 2L)
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    hash.Append(buffer.AsSpan(0, read));
                }
            }
            else
            {
                Fill(stream, buffer, SampleBytes);
                hash.Append(buffer.AsSpan(0, SampleBytes));
                stream.Seek(-SampleBytes, SeekOrigin.End);
                Fill(stream, buffer, SampleBytes);
                hash.Append(buffer.AsSpan(0, SampleBytes));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return Convert.ToHexString(hash.GetCurrentHash());
    }

    /// <summary>
    /// Hashes the whole file. <paramref name="cryptographic"/> swaps XxHash128 for SHA-256. With
    /// <paramref name="expectedSize"/>, a file that is not that size on disk is refused rather than hashed.
    /// </summary>
    public static string Full(string path, bool cryptographic, CancellationToken ct, long expectedSize = -1)
    {
        using var stream = Open(path);
        if (expectedSize >= 0 && stream.Length != expectedSize)
            throw new IOException($"it is {stream.Length:N0} bytes on disk, not the {expectedSize:N0} listed");
        if (cryptographic)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(stream));
        }
        var hash = new XxHash128();
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hash.Append(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return Convert.ToHexString(hash.GetCurrentHash());
    }

    private static FileStream Open(string path)
    {
        // A cloud placeholder or an offline file would be downloaded (or recalled) just to be hashed, and the read can
        // block for as long as its provider likes. Its attributes are read without opening it (GetFileAttributesEx),
        // live rather than from an index that may predate its dehydration, and such a file is refused instead.
        if (((uint)File.GetAttributes(path) & IndexNative.DoNotHydrate) != 0)
            throw new IOException("it is a cloud or offline placeholder, and reading it would download it");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
    }

    private static void Fill(Stream stream, byte[] buffer, int count)
    {
        var read = 0;
        while (read < count)
        {
            var chunk = stream.Read(buffer, read, count - read);
            if (chunk <= 0) break;
            read += chunk;
        }
    }
}
