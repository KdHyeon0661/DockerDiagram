using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Konscious.Security.Cryptography;

namespace DockerDiagram.Infrastructure;

/// <summary>Encrypts and authenticates the portable project JSON independently of the Windows user.</summary>
internal static class PortableProjectEncryption
{
    public const string FileFilter = "암호화 프로젝트 (*.vdm.json)|*.vdm.json";
    internal const int MaximumPayloadBytes = 64 * 1024 * 1024;
    internal const int MaximumFileBytes = ((MaximumPayloadBytes + 2) / 3) * 4 + 4096;

    private const string Format = "DockerDiagram.PortableProject";
    private const int Version = 1;
    private const string Algorithm = "AES-256-GCM";
    private const string Kdf = "Argon2id";
    private const int MemoryKiB = 65536;
    private const int Iterations = 3;
    private const int Parallelism = 4;
    private const int TagLength = 16;
    private const int NonceLength = 12;
    private const int SaltLength = 16;
    private const int KeyLength = 32;

    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes(
        FormattableString.Invariant($"{Format}\0{Version}\0{Algorithm}\0{Kdf}\0{MemoryKiB}\0{Iterations}\0{Parallelism}"));

    private static readonly JsonSerializerOptions EnvelopeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    internal static string Encrypt(ReadOnlySpan<byte> payload, string password)
    {
        if (payload.IsEmpty || payload.Length > MaximumPayloadBytes)
            throw new InvalidDataException("프로젝트 데이터 크기가 지원 범위를 벗어났습니다.");

        byte[] salt = RandomNumberGenerator.GetBytes(SaltLength);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);
        byte[] ciphertext = new byte[payload.Length];
        byte[] tag = new byte[TagLength];
        byte[] key = DeriveKey(password, salt);
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(nonce, payload, ciphertext, tag, AssociatedData);
            return JsonSerializer.Serialize(
                new Envelope(Format, Version, Algorithm, Kdf, MemoryKiB, Iterations, Parallelism, salt, nonce, tag, ciphertext),
                EnvelopeOptions);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    internal static byte[] Decrypt(ReadOnlySpan<byte> file, string password)
    {
        if (file.IsEmpty || file.Length > MaximumFileBytes)
            throw new InvalidDataException("암호화 프로젝트 파일 크기가 지원 범위를 벗어났습니다.");

        Envelope envelope = JsonSerializer.Deserialize<Envelope>(file, EnvelopeOptions) ??
            throw new InvalidDataException("암호화 프로젝트 파일을 읽을 수 없습니다.");
        if (envelope.Format != Format || envelope.Version != Version ||
            envelope.Algorithm != Algorithm || envelope.Kdf != Kdf ||
            envelope.MemoryKiB != MemoryKiB || envelope.Iterations != Iterations || envelope.Parallelism != Parallelism ||
            envelope.Salt?.Length != SaltLength || envelope.Nonce?.Length != NonceLength ||
            envelope.Tag?.Length != TagLength || envelope.Ciphertext?.Length is not (> 0 and <= MaximumPayloadBytes))
        {
            throw new InvalidDataException("지원하지 않거나 손상된 암호화 프로젝트 형식입니다.");
        }

        byte[] payload = new byte[envelope.Ciphertext.Length];
        byte[] key = DeriveKey(password, envelope.Salt);
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, payload, AssociatedData);
            return payload;
        }
        catch (CryptographicException ex)
        {
            CryptographicOperations.ZeroMemory(payload);
            throw new InvalidDataException("비밀번호가 올바르지 않거나 파일이 변경되었습니다.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(string password, byte[] salt)
    {
        if (string.IsNullOrEmpty(password) || password.Length > 1024)
            throw new InvalidDataException("비밀번호가 비어 있거나 너무 깁니다.");

        byte[] secret = Encoding.UTF8.GetBytes(password);
        try
        {
            using var argon2 = new Argon2id(secret)
            {
                Salt = salt,
                MemorySize = MemoryKiB,
                Iterations = Iterations,
                DegreeOfParallelism = Parallelism
            };
            return argon2.GetBytes(KeyLength);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private sealed record Envelope(string Format, int Version, string Algorithm, string Kdf, int MemoryKiB,
        int Iterations, int Parallelism, byte[] Salt, byte[] Nonce, byte[] Tag, byte[] Ciphertext);
}
