using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace VdeStress.Common
{
    public static class Utilities
    {
        public static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Include
        };

        public static string ToJson(object obj) => JsonConvert.SerializeObject(obj, JsonSettings);

        public static T FromJson<T>(string json) => JsonConvert.DeserializeObject<T>(json, JsonSettings);

        public static void WriteJsonAtomic(string path, object obj)
        {
            WriteTextAtomic(path, ToJson(obj));
        }

        public static void WriteTextAtomic(string path, string content)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".t" + Guid.NewGuid().ToString("N").Substring(0, 6);
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            if (File.Exists(path))
            {
                try
                {
                    File.Replace(tmp, path, null);
                    return;
                }
                catch
                {
                    File.Delete(path);
                }
            }
            File.Move(tmp, path);
        }

        public static string ComputeFileSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024))
            {
                byte[] hash = sha.ComputeHash(fs);
                return BytesToHex(hash);
            }
        }

        public static string ComputeStringSha256(string text)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                return BytesToHex(hash);
            }
        }

        private static string BytesToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static string CsvEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            if (s.IndexOfAny(new[] { ',', '"', '\t' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        public static List<string> ParseCsvLine(string line)
        {
            var fields = new List<string>();
            if (line == null) return fields;
            var sb = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            sb.Append('"');
                            i++;
                        }
                        else inQuotes = false;
                    }
                    else sb.Append(c);
                }
                else
                {
                    if (c == ',')
                    {
                        fields.Add(sb.ToString());
                        sb.Clear();
                    }
                    else if (c == '"')
                    {
                        inQuotes = true;
                    }
                    else sb.Append(c);
                }
            }
            fields.Add(sb.ToString());
            return fields;
        }

        public static bool IsScalarValue(object value, out string normalized, out double? numericValue)
        {
            normalized = null;
            numericValue = null;
            if (value == null) return false;
            var t = value.GetType();
            if (t.IsEnum)
            {
                normalized = value.ToString();
                return true;
            }
            if (value is bool b)
            {
                normalized = b ? "true" : "false";
                numericValue = b ? 1.0 : 0.0;
                return true;
            }
            if (value is string s)
            {
                if (s.Length <= 512)
                {
                    normalized = s.Trim();
                    return true;
                }
                return false;
            }
            if (value is sbyte || value is byte || value is short || value is ushort ||
                value is int || value is uint || value is long || value is ulong)
            {
                double d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                numericValue = d;
                normalized = Convert.ToString(value, CultureInfo.InvariantCulture);
                return true;
            }
            if (value is float f)
            {
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    normalized = f.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                numericValue = f;
                normalized = f.ToString("G9", CultureInfo.InvariantCulture);
                return true;
            }
            if (value is double dbl)
            {
                if (double.IsNaN(dbl) || double.IsInfinity(dbl))
                {
                    normalized = dbl.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                numericValue = dbl;
                normalized = dbl.ToString("G17", CultureInfo.InvariantCulture);
                return true;
            }
            if (value is decimal dec)
            {
                numericValue = (double)dec;
                normalized = dec.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            return false;
        }

        public static void WriteManifestSha256(string runRoot)
        {
            var sb = new StringBuilder();
            var files = Directory.GetFiles(runRoot, "*", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                string rel = f.Substring(runRoot.Length).TrimStart('\\', '/').Replace('\\', '/');
                if (rel.Equals("manifest.sha256", StringComparison.OrdinalIgnoreCase)) continue;
                if (rel.StartsWith("workcopy/", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    string h = ComputeFileSha256(f);
                    sb.AppendLine($"{h}  {rel}");
                }
                catch { }
            }
            WriteTextAtomic(Path.Combine(runRoot, "manifest.sha256"), sb.ToString());
        }

        public static string FindExecutableInPathOrHints(string exeName, params string[] hintPaths)
        {
            foreach (var h in hintPaths)
            {
                if (!string.IsNullOrEmpty(h) && File.Exists(h)) return h;
            }
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    string p = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            return "";
        }
    }

    public sealed class RotatingLogWriter : IDisposable
    {
        private readonly string _basePath;
        private readonly long _maxBytes;
        private readonly int _maxFiles;
        private readonly object _lock = new object();
        private StreamWriter _writer;
        private long _currentBytes;
        private int _fileIndex = 0;

        public RotatingLogWriter(string basePath, long maxBytes = 50L * 1024 * 1024, int maxFiles = 4)
        {
            _basePath = basePath;
            _maxBytes = maxBytes;
            _maxFiles = Math.Max(1, maxFiles);
            Directory.CreateDirectory(Path.GetDirectoryName(basePath));
            OpenNext();
        }

        private void OpenNext()
        {
            _writer?.Dispose();
            string path = $"{_basePath}.{_fileIndex % _maxFiles}.log";
            _writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false))
            {
                AutoFlush = true
            };
            _currentBytes = 0;
            _fileIndex++;
        }

        public void WriteLine(string line)
        {
            if (line == null) return;
            lock (_lock)
            {
                string formatted = $"[{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ}] {line}";
                _writer.WriteLine(formatted);
                _currentBytes += Encoding.UTF8.GetByteCount(formatted) + 2;
                if (_currentBytes >= _maxBytes)
                {
                    OpenNext();
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _writer?.Dispose();
                _writer = null;
            }
        }
    }
}
