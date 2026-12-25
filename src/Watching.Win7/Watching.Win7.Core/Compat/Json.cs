// Win7 专用：net48 没有 System.Text.Json，这里提供一个够用的替代实现。
// 只做共享源码用到的那部分：POCO / List / Dictionary / 基本类型 / 可空类型，
// 属性名映射靠 [JsonPropertyName]，忽略靠 [JsonIgnore]。
// 因为是定义在 System.Text.Json 命名空间里，共享源码的 using 一行都不用改。
#if WIN7
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace System.Text.Json
{
    public sealed class JsonSerializerOptions
    {
        public bool WriteIndented { get; set; }
        public Serialization.JsonIgnoreCondition DefaultIgnoreCondition { get; set; } = Serialization.JsonIgnoreCondition.Never;
        public bool PropertyNameCaseInsensitive { get; set; }
    }

    public sealed class JsonException : Exception
    {
        public JsonException(string message) : base(message) { }
        public JsonException(string message, Exception inner) : base(message, inner) { }
    }

    public enum JsonValueKind
    {
        Undefined = 0,
        Object = 1,
        Array = 2,
        String = 3,
        Number = 4,
        True = 5,
        False = 6,
        Null = 7
    }

    /// <summary>只读 DOM 节点（共享源码里只用到 TryGetProperty / ValueKind / EnumerateArray / Get*）。</summary>
    public struct JsonElement
    {
        private readonly object _value;
        private readonly bool _valid;

        internal JsonElement(object value)
        {
            _value = value;
            _valid = true;
        }

        public JsonValueKind ValueKind
        {
            get
            {
                if (!_valid) return JsonValueKind.Undefined;
                if (_value == null) return JsonValueKind.Null;
                if (_value is string) return JsonValueKind.String;
                if (_value is bool) return ((bool)_value) ? JsonValueKind.True : JsonValueKind.False;
                if (_value is Dictionary<string, object>) return JsonValueKind.Object;
                if (_value is List<object>) return JsonValueKind.Array;
                return JsonValueKind.Number;
            }
        }

        /// <summary>取对象里的某个属性；不是对象或没有这个键时返回 false。</summary>
        public bool TryGetProperty(string propertyName, out JsonElement value)
        {
            var map = _value as Dictionary<string, object>;
            object raw;
            if (map != null && propertyName != null && map.TryGetValue(propertyName, out raw))
            {
                value = new JsonElement(raw);
                return true;
            }
            value = default(JsonElement);
            return false;
        }

        /// <summary>数组元素（不是数组时是空序列）。</summary>
        public IEnumerable<JsonElement> EnumerateArray()
        {
            var items = _value as List<object>;
            if (items == null) yield break;
            foreach (var item in items) yield return new JsonElement(item);
        }

        /// <summary>对象的属性（不是对象时是空序列）。</summary>
        public IEnumerable<KeyValuePair<string, JsonElement>> EnumerateObject()
        {
            var map = _value as Dictionary<string, object>;
            if (map == null) yield break;
            foreach (var pair in map)
                yield return new KeyValuePair<string, JsonElement>(pair.Key, new JsonElement(pair.Value));
        }

        public int GetArrayLength()
        {
            var items = _value as List<object>;
            return items == null ? 0 : items.Count;
        }

        public string GetString()
        {
            if (_value == null) return null;
            if (_value is string s) return s;
            if (_value is bool) return ((bool)_value) ? "true" : "false";
            return Convert.ToString(_value, CultureInfo.InvariantCulture);
        }

        public bool GetBoolean()
        {
            if (_value is bool b) return b;
            if (_value is string s) return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
            if (_value == null) return false;
            return Convert.ToDouble(_value, CultureInfo.InvariantCulture) != 0;
        }

        public long GetInt64()
        {
            if (_value == null) return 0;
            if (_value is string s)
            {
                long parsedLong;
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedLong)) return parsedLong;
                double parsedDouble;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedDouble)) return (long)parsedDouble;
                return 0;
            }
            return Convert.ToInt64(_value, CultureInfo.InvariantCulture);
        }

        public int GetInt32() => (int)GetInt64();

        public double GetDouble()
        {
            if (_value == null) return 0;
            if (_value is string s)
            {
                double parsed;
                return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
            }
            return Convert.ToDouble(_value, CultureInfo.InvariantCulture);
        }

        public bool TryGetInt64(out long value)
        {
            var kind = ValueKind;
            value = (kind == JsonValueKind.Number || kind == JsonValueKind.String) ? GetInt64() : 0;
            return kind == JsonValueKind.Number || kind == JsonValueKind.String;
        }
    }

    /// <summary>够用版 JsonDocument：只有 Parse / RootElement / Dispose。</summary>
    public sealed class JsonDocument : IDisposable
    {
        private readonly object _root;

        internal JsonDocument(object root) { _root = root; }

        public static JsonDocument Parse(string json) => new JsonDocument(JsonSerializer.ParseTree(json));

        public JsonElement RootElement => new JsonElement(_root);

        public void Dispose() { }
    }

    /// <summary>够用版 JSON 序列化（只覆盖本工程用到的形状）。</summary>
    public static class JsonSerializer
    {
        private const int MaxDepth = 64;

        public static string Serialize(object value, JsonSerializerOptions options = null)
        {
            var sb = new StringBuilder(256);
            WriteValue(sb, value, options ?? new JsonSerializerOptions(), 0);
            return sb.ToString();
        }

        public static string Serialize<T>(T value, JsonSerializerOptions options = null)
            => Serialize((object)value, options);

        public static byte[] SerializeToUtf8Bytes(object value, JsonSerializerOptions options = null)
            => Encoding.UTF8.GetBytes(Serialize(value, options));

        public static byte[] SerializeToUtf8Bytes<T>(T value, JsonSerializerOptions options = null)
            => SerializeToUtf8Bytes((object)value, options);

        public static T Deserialize<T>(string json, JsonSerializerOptions options = null)
        {
            object value = Deserialize(json, typeof(T), options);
            return value == null ? default(T) : (T)value;
        }

        public static object Deserialize(string json, Type returnType, JsonSerializerOptions options = null)
        {
            if (string.IsNullOrEmpty(json)) return null;
            var parsed = new Reader(json).Parse();
            return ConvertTo(parsed, returnType, options ?? new JsonSerializerOptions());
        }

        /// <summary>给 JsonDocument 用：把 JSON 文本解析成 Dictionary/List/基本类型的树。</summary>
        internal static object ParseTree(string json)
        {
            if (string.IsNullOrEmpty(json)) throw new JsonException("JSON 文本为空");
            return new Reader(json).Parse();
        }

        // ==================== 写 ====================

        private static void WriteValue(StringBuilder sb, object value, JsonSerializerOptions options, int depth)
        {
            if (depth > MaxDepth) throw new JsonException("嵌套层级过深");
            if (value == null) { sb.Append("null"); return; }

            if (value is string s) { WriteString(sb, s); return; }
            if (value is bool b) { sb.Append(b ? "true" : "false"); return; }
            if (value is char ch) { WriteString(sb, ch.ToString()); return; }

            if (value is double d) { WriteFloating(sb, d); return; }
            if (value is float f) { WriteFloating(sb, f); return; }
            if (value is decimal m) { sb.Append(m.ToString(CultureInfo.InvariantCulture)); return; }
            if (value is byte[] bytes) { WriteString(sb, Convert.ToBase64String(bytes)); return; }

            var type = value.GetType();

            if (type.IsEnum)
            {
                sb.Append(Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                return;
            }

            if (IsNumber(type))
            {
                sb.Append(((IFormattable)value).ToString(null, CultureInfo.InvariantCulture));
                return;
            }

            if (value is IDictionary dictionary)
            {
                WriteObjectStart(sb, options, depth);
                bool first = true;
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteNewLine(sb, options, depth + 1);
                    WriteString(sb, Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "");
                    sb.Append(':');
                    if (options.WriteIndented) sb.Append(' ');
                    WriteValue(sb, entry.Value, options, depth + 1);
                }
                WriteObjectEnd(sb, options, depth, first);
                return;
            }

            if (value is IEnumerable sequence)
            {
                sb.Append('[');
                bool first = true;
                foreach (var item in sequence)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteNewLine(sb, options, depth + 1);
                    WriteValue(sb, item, options, depth + 1);
                }
                if (!first) WriteNewLine(sb, options, depth);
                sb.Append(']');
                return;
            }

            // 普通对象：按属性写
            WriteObjectStart(sb, options, depth);
            bool firstProp = true;
            foreach (var property in GetReadableProperties(type))
            {
                var ignore = property.GetCustomAttribute<Serialization.JsonIgnoreAttribute>(true);
                if (ignore != null && ignore.Condition != Serialization.JsonIgnoreCondition.Never) continue;

                object propValue;
                try { propValue = property.GetValue(value, null); }
                catch { continue; }

                if (propValue == null && options.DefaultIgnoreCondition == Serialization.JsonIgnoreCondition.WhenWritingNull) continue;

                if (!firstProp) sb.Append(',');
                firstProp = false;
                WriteNewLine(sb, options, depth + 1);
                WriteString(sb, JsonName(property));
                sb.Append(':');
                if (options.WriteIndented) sb.Append(' ');
                WriteValue(sb, propValue, options, depth + 1);
            }
            WriteObjectEnd(sb, options, depth, firstProp);
        }

        private static void WriteObjectStart(StringBuilder sb, JsonSerializerOptions options, int depth)
        {
            sb.Append('{');
        }

        private static void WriteObjectEnd(StringBuilder sb, JsonSerializerOptions options, int depth, bool empty)
        {
            if (!empty) WriteNewLine(sb, options, depth);
            sb.Append('}');
        }

        private static void WriteNewLine(StringBuilder sb, JsonSerializerOptions options, int depth)
        {
            if (!options.WriteIndented) return;
            sb.Append('\n');
            sb.Append(' ', depth * 2);
        }

        private static void WriteFloating(StringBuilder sb, double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) { sb.Append("null"); return; }
            sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void WriteFloating(StringBuilder sb, float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) { sb.Append("null"); return; }
            sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void WriteString(StringBuilder sb, string value)
        {
            sb.Append('"');
            foreach (var c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // ==================== 属性元数据 ====================

        private static PropertyInfo[] GetReadableProperties(Type type)
        {
            var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
            var list = new List<PropertyInfo>(props.Length);
            foreach (var p in props)
            {
                if (p.GetIndexParameters().Length != 0) continue;
                if (p.GetGetMethod(false) == null) continue;
                list.Add(p);
            }
            return list.ToArray();
        }

        private static string JsonName(PropertyInfo property)
        {
            var attr = property.GetCustomAttribute<Serialization.JsonPropertyNameAttribute>(true);
            return attr != null && !string.IsNullOrEmpty(attr.Name) ? attr.Name : property.Name;
        }

        private static bool IsNumber(Type type)
        {
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.Byte:
                case TypeCode.SByte:
                case TypeCode.Int16:
                case TypeCode.UInt16:
                case TypeCode.Int32:
                case TypeCode.UInt32:
                case TypeCode.Int64:
                case TypeCode.UInt64:
                    return true;
                default:
                    return false;
            }
        }

        // ==================== 读 ====================

        private sealed class Reader
        {
            private readonly string _text;
            private int _pos;

            public Reader(string text) { _text = text; }

            public object Parse()
            {
                SkipWhitespace();
                var value = ParseValue();
                SkipWhitespace();
                if (_pos < _text.Length) throw new JsonException("JSON 末尾有多余字符");
                return value;
            }

            private void SkipWhitespace()
            {
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') { _pos++; continue; }
                    break;
                }
            }

            private object ParseValue()
            {
                SkipWhitespace();
                if (_pos >= _text.Length) throw new JsonException("JSON 意外结束");

                char c = _text[_pos];
                switch (c)
                {
                    case '{': return ParseObject();
                    case '[': return ParseArray();
                    case '"': return ParseString();
                    case 't': Expect("true"); return true;
                    case 'f': Expect("false"); return false;
                    case 'n': Expect("null"); return null;
                    default: return ParseNumber();
                }
            }

            private void Expect(string literal)
            {
                if (_pos + literal.Length > _text.Length ||
                    string.CompareOrdinal(_text, _pos, literal, 0, literal.Length) != 0)
                    throw new JsonException("无法识别的 JSON 字面量");
                _pos += literal.Length;
            }

            private Dictionary<string, object> ParseObject()
            {
                var map = new Dictionary<string, object>(StringComparer.Ordinal);
                _pos++;     // {
                SkipWhitespace();
                if (_pos < _text.Length && _text[_pos] == '}') { _pos++; return map; }

                while (true)
                {
                    SkipWhitespace();
                    if (_pos >= _text.Length || _text[_pos] != '"') throw new JsonException("对象的键必须是字符串");
                    var key = ParseString();
                    SkipWhitespace();
                    if (_pos >= _text.Length || _text[_pos] != ':') throw new JsonException("缺少 ':'");
                    _pos++;
                    map[key] = ParseValue();
                    SkipWhitespace();
                    if (_pos >= _text.Length) throw new JsonException("对象没有闭合");
                    if (_text[_pos] == ',') { _pos++; continue; }
                    if (_text[_pos] == '}') { _pos++; return map; }
                    throw new JsonException("对象里出现意外字符");
                }
            }

            private List<object> ParseArray()
            {
                var list = new List<object>();
                _pos++;     // [
                SkipWhitespace();
                if (_pos < _text.Length && _text[_pos] == ']') { _pos++; return list; }

                while (true)
                {
                    list.Add(ParseValue());
                    SkipWhitespace();
                    if (_pos >= _text.Length) throw new JsonException("数组没有闭合");
                    if (_text[_pos] == ',') { _pos++; continue; }
                    if (_text[_pos] == ']') { _pos++; return list; }
                    throw new JsonException("数组里出现意外字符");
                }
            }

            private string ParseString()
            {
                _pos++;     // "
                var sb = new StringBuilder();
                while (true)
                {
                    if (_pos >= _text.Length) throw new JsonException("字符串没有闭合");
                    char c = _text[_pos++];
                    if (c == '"') return sb.ToString();
                    if (c != '\\') { sb.Append(c); continue; }

                    if (_pos >= _text.Length) throw new JsonException("转义字符不完整");
                    char esc = _text[_pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (_pos + 4 > _text.Length) throw new JsonException("\\u 转义不完整");
                            var hex = _text.Substring(_pos, 4);
                            _pos += 4;
                            sb.Append((char)int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                            break;
                        default: throw new JsonException("未知转义字符 '\\" + esc + "'");
                    }
                }
            }

            private object ParseNumber()
            {
                int start = _pos;
                bool isFloat = false;
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if ((c >= '0' && c <= '9') || c == '-' || c == '+') { _pos++; continue; }
                    if (c == '.' || c == 'e' || c == 'E') { isFloat = true; _pos++; continue; }
                    break;
                }

                if (_pos == start) throw new JsonException("无法识别的 JSON 值");
                var text = _text.Substring(start, _pos - start);

                if (isFloat)
                {
                    double d;
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                        throw new JsonException("数字格式不对：" + text);
                    return d;
                }

                long l;
                if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
                {
                    double d;
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                        throw new JsonException("数字格式不对：" + text);
                    return d;
                }
                return l;
            }
        }

        // ==================== 映射到强类型 ====================

        private static object ConvertTo(object value, Type targetType, JsonSerializerOptions options)
        {
            if (targetType == null) return value;

            var underlying = Nullable.GetUnderlyingType(targetType);
            if (underlying != null)
            {
                if (value == null) return null;
                return ConvertTo(value, underlying, options);
            }

            if (value == null)
            {
                if (targetType.IsValueType) return Activator.CreateInstance(targetType);
                return null;
            }

            if (targetType == typeof(object)) return value;
            if (targetType == typeof(string)) return value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture);

            if (targetType.IsEnum)
            {
                if (value is string enumText) return Enum.Parse(targetType, enumText, true);
                return Enum.ToObject(targetType, Convert.ToInt64(value, CultureInfo.InvariantCulture));
            }

            if (targetType == typeof(byte[]))
            {
                return value is string base64 ? Convert.FromBase64String(base64) : null;
            }

            if (targetType.IsPrimitive || targetType == typeof(decimal))
            {
                return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
            }

            if (targetType == typeof(Guid))
            {
                return value is string g ? new Guid(g) : Guid.Empty;
            }

            if (targetType == typeof(DateTime))
            {
                if (value is string dt) return DateTime.Parse(dt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                return DateTime.MinValue;
            }

            if (targetType.IsArray)
            {
                var elementType = targetType.GetElementType();
                var items = value as List<object>;
                if (items == null) return null;
                var array = Array.CreateInstance(elementType, items.Count);
                for (int i = 0; i < items.Count; i++) array.SetValue(ConvertTo(items[i], elementType, options), i);
                return array;
            }

            if (targetType.IsGenericType)
            {
                var def = targetType.GetGenericTypeDefinition();

                if (def == typeof(List<>) || def == typeof(IList<>) || def == typeof(ICollection<>) ||
                    def == typeof(IEnumerable<>) || def == typeof(IReadOnlyList<>) || def == typeof(IReadOnlyCollection<>))
                {
                    var elementType = targetType.GetGenericArguments()[0];
                    var items = value as List<object>;
                    if (items == null) return null;
                    var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType));
                    foreach (var item in items) list.Add(ConvertTo(item, elementType, options));
                    return list;
                }

                if (def == typeof(Dictionary<,>) && targetType.GetGenericArguments()[0] == typeof(string))
                {
                    var valueType = targetType.GetGenericArguments()[1];
                    var map = value as Dictionary<string, object>;
                    if (map == null) return null;
                    var dict = (IDictionary)Activator.CreateInstance(targetType);
                    foreach (var pair in map) dict[pair.Key] = ConvertTo(pair.Value, valueType, options);
                    return dict;
                }
            }

            // 普通对象
            var source = value as Dictionary<string, object>;
            if (source == null) return null;

            object instance;
            try { instance = Activator.CreateInstance(targetType); }
            catch { return null; }

            foreach (var property in targetType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length != 0) continue;
                var setter = property.GetSetMethod(false);
                if (setter == null) continue;
                if (property.GetCustomAttribute<Serialization.JsonIgnoreAttribute>(true) != null) continue;

                var name = JsonName(property);
                object raw;
                if (!source.TryGetValue(name, out raw))
                {
                    if (!options.PropertyNameCaseInsensitive) continue;
                    foreach (var pair in source)
                    {
                        if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) { raw = pair.Value; break; }
                    }
                    if (raw == null) continue;
                }

                try { property.SetValue(instance, ConvertTo(raw, property.PropertyType, options), null); }
                catch { /* 单字段类型不对就跳过，别让整条消息失败 */ }
            }
            return instance;
        }
    }
}

namespace System.Text.Json.Serialization
{
    public enum JsonIgnoreCondition
    {
        Never = 0,
        Always = 1,
        WhenWritingDefault = 2,
        WhenWritingNull = 3
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public sealed class JsonPropertyNameAttribute : Attribute
    {
        public string Name { get; }
        public JsonPropertyNameAttribute(string name) { Name = name; }
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public sealed class JsonIgnoreAttribute : Attribute
    {
        public JsonIgnoreCondition Condition { get; set; } = JsonIgnoreCondition.Always;
    }
}
#endif
