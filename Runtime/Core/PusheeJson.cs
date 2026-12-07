#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Pushee
{
    /// <summary>
    /// A small, dependency-free JSON reader and writer (the core runs in Unity, where System.Text.Json is
    /// not available). Objects parse to <see cref="Dictionary{TKey,TValue}"/> of string to object?, arrays
    /// to <see cref="List{T}"/> of object?, numbers to <see cref="long"/> (integers that fit) or
    /// <see cref="double"/>, plus string, bool and null. Objects are written in insertion order.
    /// </summary>
    public static class PusheeJson
    {
        private const int MaxDepth = 128;

        /// <summary>Parses one JSON value. Throws <see cref="FormatException"/> on invalid input.</summary>
        public static object? Parse(string json)
        {
            if (json == null)
            {
                throw new ArgumentNullException(nameof(json));
            }

            var reader = new Reader(json);
            reader.SkipWhitespace();
            object? value = reader.ReadValue(0);
            reader.SkipWhitespace();
            if (!reader.AtEnd)
            {
                throw new FormatException("Unexpected data after the JSON value.");
            }

            return value;
        }

        /// <summary>Like <see cref="Parse"/>, but returns false instead of throwing.</summary>
        public static bool TryParse(string? json, out object? value)
        {
            value = null;
            if (json == null)
            {
                return false;
            }

            try
            {
                value = Parse(json);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        /// <summary>
        /// Writes null, strings, booleans, numbers, dictionaries with string keys and other enumerables.
        /// Non-finite numbers and other types throw <see cref="ArgumentException"/>.
        /// </summary>
        public static string Serialize(object? value)
        {
            var sb = new StringBuilder();
            Write(sb, value, 0);
            return sb.ToString();
        }

        /// <summary>True for the CLR number types (bool is not a number).</summary>
        public static bool IsNumber(object? value)
        {
            return value is sbyte || value is byte || value is short || value is ushort || value is int || value is uint
                || value is long || value is ulong || value is float || value is double || value is decimal;
        }

        /// <summary>A number as double (for comparisons and range checks).</summary>
        public static double ToDouble(object value)
        {
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        /// <summary>A scalar as the string the server stores (numbers and booleans as JSON text).</summary>
        public static string ToScalarString(object? value)
        {
            if (value is string s)
            {
                return s;
            }

            return Serialize(value);
        }

        private static void Write(StringBuilder sb, object? value, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new ArgumentException("JSON value is nested too deeply.");
            }

            switch (value)
            {
                case null:
                    sb.Append("null");
                    return;
                case string s:
                    WriteString(sb, s);
                    return;
                case bool b:
                    sb.Append(b ? "true" : "false");
                    return;
                case double d:
                    WriteDouble(sb, d);
                    return;
                case float f:
                    if (float.IsNaN(f) || float.IsInfinity(f))
                    {
                        throw new ArgumentException("JSON cannot hold NaN or Infinity.");
                    }

                    sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case decimal m:
                    sb.Append(m.ToString(CultureInfo.InvariantCulture));
                    return;
                case sbyte _:
                case byte _:
                case short _:
                case ushort _:
                case int _:
                case uint _:
                case long _:
                case ulong _:
                    sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                    return;
                case IDictionary dictionary:
                    WriteObject(sb, dictionary, depth);
                    return;
                case IEnumerable enumerable:
                    WriteArray(sb, enumerable, depth);
                    return;
                default:
                    throw new ArgumentException("Unsupported JSON value of type " + value.GetType().Name + ".");
            }
        }

        private static void WriteObject(StringBuilder sb, IDictionary dictionary, int depth)
        {
            sb.Append('{');
            bool first = true;
            foreach (DictionaryEntry entry in dictionary)
            {
                if (!first)
                {
                    sb.Append(',');
                }

                first = false;
                WriteString(sb, Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty);
                sb.Append(':');
                Write(sb, entry.Value, depth + 1);
            }

            sb.Append('}');
        }

        private static void WriteArray(StringBuilder sb, IEnumerable enumerable, int depth)
        {
            sb.Append('[');
            bool first = true;
            foreach (object? item in enumerable)
            {
                if (!first)
                {
                    sb.Append(',');
                }

                first = false;
                Write(sb, item, depth + 1);
            }

            sb.Append(']');
        }

        private static void WriteDouble(StringBuilder sb, double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d))
            {
                throw new ArgumentException("JSON cannot hold NaN or Infinity.");
            }

            if (d == Math.Floor(d) && Math.Abs(d) < 1e15)
            {
                // 7.0 is written as 7, like JSON.stringify.
                sb.Append(((long)d).ToString(CultureInfo.InvariantCulture));
                return;
            }

            sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"':
                        sb.Append("\\\"");
                        break;
                    case '\\':
                        sb.Append("\\\\");
                        break;
                    case '\b':
                        sb.Append("\\b");
                        break;
                    case '\f':
                        sb.Append("\\f");
                        break;
                    case '\n':
                        sb.Append("\\n");
                        break;
                    case '\r':
                        sb.Append("\\r");
                        break;
                    case '\t':
                        sb.Append("\\t");
                        break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }

                        break;
                }
            }

            sb.Append('"');
        }

        private sealed class Reader
        {
            private readonly string _s;
            private int _i;

            public Reader(string s)
            {
                _s = s;
            }

            public bool AtEnd => _i >= _s.Length;

            public void SkipWhitespace()
            {
                while (_i < _s.Length && (_s[_i] == ' ' || _s[_i] == '\t' || _s[_i] == '\n' || _s[_i] == '\r'))
                {
                    _i++;
                }
            }

            public object? ReadValue(int depth)
            {
                if (depth > MaxDepth)
                {
                    throw new FormatException("JSON is nested too deeply.");
                }

                if (AtEnd)
                {
                    throw new FormatException("Unexpected end of JSON.");
                }

                char c = _s[_i];
                switch (c)
                {
                    case '{':
                        return ReadObject(depth);
                    case '[':
                        return ReadArray(depth);
                    case '"':
                        return ReadString();
                    case 't':
                        Expect("true");
                        return true;
                    case 'f':
                        Expect("false");
                        return false;
                    case 'n':
                        Expect("null");
                        return null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9'))
                        {
                            return ReadNumber();
                        }

                        throw new FormatException("Unexpected character in JSON.");
                }
            }

            private void Expect(string literal)
            {
                if (string.CompareOrdinal(_s, _i, literal, 0, literal.Length) != 0)
                {
                    throw new FormatException("Invalid JSON literal.");
                }

                _i += literal.Length;
            }

            private Dictionary<string, object?> ReadObject(int depth)
            {
                var result = new Dictionary<string, object?>();
                _i++; // {
                SkipWhitespace();
                if (!AtEnd && _s[_i] == '}')
                {
                    _i++;
                    return result;
                }

                while (true)
                {
                    SkipWhitespace();
                    if (AtEnd || _s[_i] != '"')
                    {
                        throw new FormatException("Expected a property name.");
                    }

                    string key = ReadString();
                    SkipWhitespace();
                    if (AtEnd || _s[_i] != ':')
                    {
                        throw new FormatException("Expected ':'.");
                    }

                    _i++;
                    SkipWhitespace();
                    object? value = ReadValue(depth + 1);
                    // Duplicate keys: the last one wins, like JSON.parse.
                    result[key] = value;
                    SkipWhitespace();
                    if (AtEnd)
                    {
                        throw new FormatException("Unexpected end of JSON object.");
                    }

                    if (_s[_i] == ',')
                    {
                        _i++;
                        continue;
                    }

                    if (_s[_i] == '}')
                    {
                        _i++;
                        return result;
                    }

                    throw new FormatException("Expected ',' or '}'.");
                }
            }

            private List<object?> ReadArray(int depth)
            {
                var result = new List<object?>();
                _i++; // [
                SkipWhitespace();
                if (!AtEnd && _s[_i] == ']')
                {
                    _i++;
                    return result;
                }

                while (true)
                {
                    SkipWhitespace();
                    result.Add(ReadValue(depth + 1));
                    SkipWhitespace();
                    if (AtEnd)
                    {
                        throw new FormatException("Unexpected end of JSON array.");
                    }

                    if (_s[_i] == ',')
                    {
                        _i++;
                        continue;
                    }

                    if (_s[_i] == ']')
                    {
                        _i++;
                        return result;
                    }

                    throw new FormatException("Expected ',' or ']'.");
                }
            }

            private string ReadString()
            {
                _i++; // opening quote
                var sb = new StringBuilder();
                while (true)
                {
                    if (AtEnd)
                    {
                        throw new FormatException("Unterminated JSON string.");
                    }

                    char c = _s[_i++];
                    if (c == '"')
                    {
                        return sb.ToString();
                    }

                    if (c < 0x20)
                    {
                        throw new FormatException("Control character in JSON string.");
                    }

                    if (c != '\\')
                    {
                        sb.Append(c);
                        continue;
                    }

                    if (AtEnd)
                    {
                        throw new FormatException("Unterminated escape.");
                    }

                    char e = _s[_i++];
                    switch (e)
                    {
                        case '"':
                            sb.Append('"');
                            break;
                        case '\\':
                            sb.Append('\\');
                            break;
                        case '/':
                            sb.Append('/');
                            break;
                        case 'b':
                            sb.Append('\b');
                            break;
                        case 'f':
                            sb.Append('\f');
                            break;
                        case 'n':
                            sb.Append('\n');
                            break;
                        case 'r':
                            sb.Append('\r');
                            break;
                        case 't':
                            sb.Append('\t');
                            break;
                        case 'u':
                            if (_i + 4 > _s.Length)
                            {
                                throw new FormatException("Invalid \\u escape.");
                            }

                            int code;
                            if (!int.TryParse(_s.Substring(_i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code))
                            {
                                throw new FormatException("Invalid \\u escape.");
                            }

                            sb.Append((char)code);
                            _i += 4;
                            break;
                        default:
                            throw new FormatException("Invalid escape in JSON string.");
                    }
                }
            }

            private object ReadNumber()
            {
                int start = _i;
                if (_s[_i] == '-')
                {
                    _i++;
                }

                bool integral = true;
                int digits = ReadDigits();
                if (digits == 0)
                {
                    throw new FormatException("Invalid JSON number.");
                }

                if (!AtEnd && _s[_i] == '.')
                {
                    integral = false;
                    _i++;
                    if (ReadDigits() == 0)
                    {
                        throw new FormatException("Invalid JSON number.");
                    }
                }

                if (!AtEnd && (_s[_i] == 'e' || _s[_i] == 'E'))
                {
                    integral = false;
                    _i++;
                    if (!AtEnd && (_s[_i] == '+' || _s[_i] == '-'))
                    {
                        _i++;
                    }

                    if (ReadDigits() == 0)
                    {
                        throw new FormatException("Invalid JSON number.");
                    }
                }

                string text = _s.Substring(start, _i - start);
                if (integral && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long l))
                {
                    return l;
                }

                // TryParse, not Parse: Mono (Unity) throws OverflowException for "1e999", which would
                // escape TryParse callers that only expect FormatException.
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || double.IsNaN(d) || double.IsInfinity(d))
                {
                    throw new FormatException("JSON number out of range.");
                }

                return d;
            }

            private int ReadDigits()
            {
                int start = _i;
                while (_i < _s.Length && _s[_i] >= '0' && _s[_i] <= '9')
                {
                    _i++;
                }

                return _i - start;
            }
        }
    }
}
