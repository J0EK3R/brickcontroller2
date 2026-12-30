// VariantReading: tolerant decoding of D-Bus property values (Tmds.DBus.Protocol VariantValue).
using System;
using System.Collections.Generic;
using System.Linq;
using Tmds.DBus.Protocol;

namespace BrickController2.Linux.BlueZ;

/// <summary>
/// Reads values out of <see cref="VariantValue"/>s whatever the library made of the surrounding variant. Tmds.DBus.Protocol
/// 0.95 hands out the values of an <c>a{sv}</c> / <c>a{qv}</c> already unwrapped (an <c>ay</c> is an Array, not a Variant),
/// older shapes and hand built values may still carry the Variant wrapper; asking an unwrapped value for its inner variant
/// throws. Every reader here accepts both shapes.
/// </summary>
internal static class VariantReading
{
    /// <summary>
    /// Removes a Variant wrapper when there is one.
    /// </summary>
    public static VariantValue Unwrap(VariantValue value) => value.Type == VariantValueType.Variant ? value.GetVariantValue() : value;

    /// <summary>
    /// A boolean.
    /// </summary>
    public static bool Bool(VariantValue value) => Unwrap(value).GetBool();

    /// <summary>
    /// A byte.
    /// </summary>
    public static byte Byte(VariantValue value) => Unwrap(value).GetByte();

    /// <summary>
    /// A signed 16 bit integer.
    /// </summary>
    public static short Int16(VariantValue value) => Unwrap(value).GetInt16();

    /// <summary>
    /// A string.
    /// </summary>
    public static string String(VariantValue value) => Unwrap(value).GetString();

    /// <summary>
    /// A byte array (<c>ay</c>), or null when the value is not one.
    /// </summary>
    public static byte[]? BytesOrNull(VariantValue value)
    {
        try
        {
            var inner = Unwrap(value);
            return inner.Type == VariantValueType.Array ? inner.GetArray<byte>().ToArray() : null;
        }
        catch (InvalidOperationException)
        {
            return null; // an array of something else
        }
    }

    /// <summary>
    /// A string array (<c>as</c>); empty when the value is not one.
    /// </summary>
    public static IReadOnlyList<string> Strings(VariantValue value)
    {
        try
        {
            var inner = Unwrap(value);
            return inner.Type == VariantValueType.Array ? inner.GetArray<string>().ToList() : [];
        }
        catch (InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>
    /// The entries of a dictionary value whose keys and byte-array values are well formed; malformed entries are skipped.
    /// </summary>
    /// <typeparam name="TKey">Key type: <see cref="ushort"/> or <see cref="string"/>.</typeparam>
    /// <param name="value">The dictionary (<c>a{qv}</c> or <c>a{sv}</c>, with or without variant wrapper).</param>
    /// <param name="key">Reads one key.</param>
    public static List<KeyValuePair<TKey, byte[]>> ByteDictionary<TKey>(VariantValue value, Func<VariantValue, TKey> key)
    {
        var result = new List<KeyValuePair<TKey, byte[]>>();
        VariantValue dictionary;
        try
        {
            dictionary = Unwrap(value);
            if (dictionary.Type != VariantValueType.Dictionary)
            {
                return result;
            }
        }
        catch (InvalidOperationException)
        {
            return result;
        }

        for (var i = 0; i < dictionary.Count; i++)
        {
            try
            {
                var entry = dictionary.GetDictionaryEntry(i);
                if (BytesOrNull(entry.Value) is { } bytes)
                {
                    result.Add(new KeyValuePair<TKey, byte[]>(key(Unwrap(entry.Key)), bytes));
                }
            }
            catch (InvalidOperationException)
            {
                // malformed entry: skip it, keep the others
            }
        }

        return result;
    }
}
