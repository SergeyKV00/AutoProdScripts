using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AutoProdScripts.Core.Ai;

/// <summary>
/// Постоянные псевдонимы вместо личных данных. Наружу (в инструменты) не выдаётся: иначе перебором
/// можно было бы узнать, какому значению соответствует псевдоним.
/// </summary>
internal interface IPseudonymProvider
{
    int AlgorithmVersion { get; }
    int KeyVersion { get; }

    /// <param name="normalized">Значение после <see cref="ValueNormalizer"/>.</param>
    string Create(PersonalKind kind, string normalized);
}

/// <summary>
/// HMAC-SHA256 на ключе этого ПК. Подключение, база и колонка в расчёт не входят: у одного человека
/// один псевдоним во всех базах.
/// </summary>
internal sealed class LocalPseudonymProvider(PseudonymKey key) : IPseudonymProvider
{
    public const int Algorithm = 1;

    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public int AlgorithmVersion => Algorithm;

    public int KeyVersion => key.Version;

    public string Create(PersonalKind kind, string normalized)
    {
        var category = kind switch
        {
            PersonalKind.Iin => "IIN",
            PersonalKind.Phone => "PHONE",
            PersonalKind.Email => "EMAIL",
            PersonalKind.Person => "PERSON",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        // Перед каждой частью её длина: части нельзя сдвинуть и получить тот же вход.
        using var input = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var part in new[] { Algorithm.ToString(), category, normalized })
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            input.Write(length);
            input.Write(bytes);
        }

        return category + "_" + Encode(HMACSHA256.HashData(key.Secret, input.ToArray()).AsSpan(0, 16));
    }

    /// <summary>128 бит — 26 знаков Base32 Crockford; два старших бита первого знака нулевые.</summary>
    private static string Encode(ReadOnlySpan<byte> bytes)
    {
        var value = BinaryPrimitives.ReadUInt128BigEndian(bytes);
        var text = new char[26];
        for (var i = text.Length - 1; i >= 0; i--)
        {
            text[i] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }

        return new string(text);
    }
}
