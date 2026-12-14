// SPDX-License-Identifier: Apache-2.0
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Boodskap
{
    /// <summary>Values to JSON, written by hand: no reflection, the names in the order they were given.</summary>
    internal static class Json
    {
        internal static byte[] Bytes(object? value)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                Write(writer, value, 0);
            }
            return buffer.WrittenSpan.ToArray();
        }

        private static void Write(Utf8JsonWriter writer, object? value, int depth)
        {
            if (depth > 32) throw new BoodskapException("The values are nested too deep to send.");
            switch (value)
            {
                case null: writer.WriteNullValue(); break;
                case string text: writer.WriteStringValue(text); break;
                case bool flag: writer.WriteBooleanValue(flag); break;
                case int number: writer.WriteNumberValue(number); break;
                case long number: writer.WriteNumberValue(number); break;
                case double number: Number(writer, number); break;
                case float number: Number(writer, number); break;
                case decimal number: writer.WriteNumberValue(number); break;
                case short number: writer.WriteNumberValue(number); break;
                case byte number: writer.WriteNumberValue(number); break;
                case sbyte number: writer.WriteNumberValue(number); break;
                case ushort number: writer.WriteNumberValue(number); break;
                case uint number: writer.WriteNumberValue(number); break;
                case ulong number: writer.WriteNumberValue(number); break;
                case char letter: writer.WriteStringValue(letter.ToString()); break;
                case JsonElement element:
                    if (element.ValueKind == JsonValueKind.Undefined) writer.WriteNullValue();
                    else element.WriteTo(writer);
                    break;
                case JsonDocument document: document.RootElement.WriteTo(writer); break;
                case JsonNode node: node.WriteTo(writer); break;
                case DateTimeOffset moment: writer.WriteStringValue(moment.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)); break;
                case DateTime moment: writer.WriteStringValue(moment.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)); break;
                case Guid id: writer.WriteStringValue(id.ToString()); break;
                case Enum word: writer.WriteStringValue(word.ToString()); break;
                case IEnumerable<KeyValuePair<string, object?>> named:
                    writer.WriteStartObject();
                    foreach (var pair in named)
                    {
                        writer.WritePropertyName(pair.Key);
                        Write(writer, pair.Value, depth + 1);
                    }
                    writer.WriteEndObject();
                    break;
                case IDictionary named:
                    writer.WriteStartObject();
                    foreach (DictionaryEntry pair in named)
                    {
                        writer.WritePropertyName(Convert.ToString(pair.Key, CultureInfo.InvariantCulture) ?? "");
                        Write(writer, pair.Value, depth + 1);
                    }
                    writer.WriteEndObject();
                    break;
                case IEnumerable list:
                    writer.WriteStartArray();
                    foreach (var item in list) Write(writer, item, depth + 1);
                    writer.WriteEndArray();
                    break;
                default:
                    throw new BoodskapException("A value of the type " + value.GetType().Name + " cannot be sent. Send text, numbers, true or false, lists, or a dictionary of them.");
            }
        }

        private static void Number(Utf8JsonWriter writer, double number)
        {
            if (double.IsNaN(number) || double.IsInfinity(number)) throw new BoodskapException("A number that is not a number cannot be sent.");
            writer.WriteNumberValue(number);
        }

        /// <summary>What a JSON value is in C#: true or false, a whole number (long), a number (double), text, or null.</summary>
        internal static object? Plain(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.String: return value.GetString();
                case JsonValueKind.Number: return value.TryGetInt64(out var whole) ? (object)whole : value.GetDouble();
                case JsonValueKind.Null:
                case JsonValueKind.Undefined: return null;
                default: return value.Clone();
            }
        }

        internal static JsonElement Parse(byte[] body)
        {
            if (body.Length == 0) return default;
            try
            {
                using var document = JsonDocument.Parse(body);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return default;
            }
        }

        internal static string? Text(JsonElement value, string name)
            => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.String ? found.GetString() : null;

        internal static double? NumberOf(JsonElement value, string name)
            => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.Number ? found.GetDouble() : (double?)null;
    }
}
