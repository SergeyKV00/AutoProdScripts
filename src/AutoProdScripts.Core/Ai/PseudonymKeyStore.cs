using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace AutoProdScripts.Core.Ai;

/// <summary>Ключа нет или он не читается. Новый вместо него не создаётся: прежние псевдонимы перестали бы совпадать.</summary>
internal sealed class PseudonymKeyUnavailableException() : Exception(Code)
{
    public const string Code = "pseudonym_key_unavailable";
}

/// <summary>Ключ в памяти; при освобождении затирается.</summary>
internal sealed class PseudonymKey : IDisposable
{
    public const int Size = 32;

    // Закреплён: сборщик мусора не оставит копию при перемещении.
    private readonly byte[] _secret = GC.AllocateArray<byte>(Size, pinned: true);
    private bool _disposed;

    public PseudonymKey(int version, Guid id, ReadOnlySpan<byte> secret)
    {
        if (secret.Length != Size)
            throw new ArgumentException("Неверная длина ключа.", nameof(secret));
        Version = version;
        Id = id;
        secret.CopyTo(_secret);
    }

    public int Version { get; }
    public Guid Id { get; }

    public ReadOnlySpan<byte> Secret
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _secret;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        CryptographicOperations.ZeroMemory(_secret);
    }
}

/// <summary>
/// Ключ псевдонимов в файле, зашифрованном DPAPI для текущего пользователя. Идентификатор ключа хранится
/// и в истории: по нему видно, что файл пропал или подменён.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PseudonymKeyStore(string path, AiHistoryStore history)
{
    private const int CurrentVersion = 1;
    private const int PlainSize = 4 + 16 + PseudonymKey.Size;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoProdScripts", "ai-pseudonym.key");

    /// <exception cref="PseudonymKeyUnavailableException">Ключ был, но прочитать его нельзя.</exception>
    public PseudonymKey Open()
    {
        // Сначала идентификатор, потом файл: другой процесс пишет их в обратном порядке.
        var known = history.PseudonymKeyId();
        var key = Read();
        if (key is null)
        {
            if (known is not null)
                throw new PseudonymKeyUnavailableException();
            Create();
            key = Read() ?? throw new PseudonymKeyUnavailableException();
        }

        try
        {
            if (history.SavePseudonymKeyId(key.Id.ToString("N")) != key.Id.ToString("N"))
                throw new PseudonymKeyUnavailableException();
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>Удалить ключ: следующий вызов создаст новый, и прежние псевдонимы перестанут совпадать с новыми.</summary>
    public void Reset() => history.Write(db =>
    {
        File.Delete(path);
        db.Execute("DELETE FROM settings WHERE name = 'pseudonym_key_id';");
        return 0;
    });

    /// <returns>null — файла нет.</returns>
    private PseudonymKey? Read()
    {
        byte[]? plain = null;
        try
        {
            plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            var version = plain.Length == PlainSize ? BinaryPrimitives.ReadInt32BigEndian(plain) : 0;
            return version == CurrentVersion
                ? new PseudonymKey(version, new Guid(plain.AsSpan(4, 16)), plain.AsSpan(20))
                : throw new PseudonymKeyUnavailableException();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            // Подробности не передаём: в них путь с именем пользователя.
            throw new PseudonymKeyUnavailableException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Создать ключ. Если другой процесс успел раньше, остаётся его файл.</summary>
    private void Create()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var plain = GC.AllocateArray<byte>(PlainSize, pinned: true);
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(plain, CurrentVersion);
            Guid.NewGuid().TryWriteBytes(plain.AsSpan(4));
            RandomNumberGenerator.Fill(plain.AsSpan(20));
            using (var file = AiPrivateFile.CreateNew(temp))
            {
                file.Write(ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
                file.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temp, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
            }
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new PseudonymKeyUnavailableException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            File.Delete(temp);
        }
    }
}
