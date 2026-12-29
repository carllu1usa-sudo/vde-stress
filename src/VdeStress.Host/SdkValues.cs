using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using VdeStress.Common;

namespace VdeStress.Host
{
    /// <summary>
    /// Turns the outputs of a tool into text that can be compared, and files into inputs. Knows no SDK type by name:
    /// geometry is read through its public properties, images through a conversion from or to a Bitmap.
    /// </summary>
    internal static class SdkValues
    {
        private const int MaxDepth = 2, MaxItems = 100, MaxValues = 400;

        // They change from run to run or from process to process without the result being different.
        private static readonly string[] Volatile = { "Handle", "Pointer", "Ptr", "Time", "Date", "Tag", "Guid", "HashCode", "SyncRoot" };

        /// <summary>Adds everything comparable in an output that is not a plain value. Says in "unread" what is left out.</summary>
        public static void Flatten(string key, object value, IDictionary<string, string> into, ICollection<string> unread)
        {
            string type = value.GetType().Name;
            int before = into.Count;
            bool cut = false;
            if (Image(value, out string print, out string problem))
            {
                if (print != null) into[key] = print; else unread.Add($"{key}（{type}）：{problem}");
                return;
            }
            Walk(key, value, 0, into, before + MaxValues, ref cut);
            if (into.Count == before) unread.Add($"{key}（{type}）：没有可以比对的内容");
            else if (cut) unread.Add($"{key}（{type}）：内容太多，只比对了一部分");
        }

        private static void Walk(string key, object value, int depth, IDictionary<string, string> into, int limit, ref bool cut)
        {
            if (into.Count >= limit) { cut = true; return; }
            if (Utilities.IsScalarValue(value, out string text, out _)) { into[key] = text; return; }
            if (value is string || value is IntPtr || value is UIntPtr || value is Delegate || value is Type || value is Stream) return;
            if (depth > 0 && Image(value, out string print, out _)) { if (print != null) into[key] = print; return; }
            if (value is IEnumerable items)
            {
                int n = 0;
                foreach (object item in items)
                {
                    if (n >= MaxItems) { cut = true; break; }
                    if (item != null) Walk($"{key}[{n}]", item, depth + 1, into, limit, ref cut);
                    n++;
                }
                into[key + ".Count"] = n < MaxItems ? n.ToString(CultureInfo.InvariantCulture) : (value as ICollection)?.Count.ToString(CultureInfo.InvariantCulture) ?? n + "+";
                return;
            }
            if (depth > MaxDepth) return;
            foreach (var p in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (!p.CanRead || p.GetIndexParameters().Length > 0 || Volatile.Any(w => p.Name.EndsWith(w, StringComparison.Ordinal))) continue;
                object part;
                try { part = p.GetValue(value); } catch (TargetInvocationException) { continue; }
                if (part != null) Walk(key + "." + p.Name, part, depth + 1, into, limit, ref cut);
            }
        }

        /// <returns>true when the value is an image; the print is null when its pixels could not be read</returns>
        private static bool Image(object value, out string print, out string problem)
        {
            print = null;
            problem = "";
#if NETFRAMEWORK
            var bmp = value as System.Drawing.Bitmap;
            MethodInfo convert = bmp != null ? null : value.GetType().GetMethod("ToBitmap", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (bmp == null && (convert == null || !typeof(System.Drawing.Image).IsAssignableFrom(convert.ReturnType))) return false;
            try
            {
                if (convert != null) bmp = convert.Invoke(value, null) as System.Drawing.Bitmap;
                if (bmp == null) { problem = "图像是空的"; return true; }
                print = Print(bmp);
            }
            catch (Exception ex) { problem = "图像读不出来：" + (ex.InnerException ?? ex).Message; }
            finally { if (convert != null) bmp?.Dispose(); }
            return true;
#else
            return false;
#endif
        }

#if NETFRAMEWORK
        private static string Print(System.Drawing.Bitmap bmp)
        {
            var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, bmp.PixelFormat);
            try
            {
                int bits = System.Drawing.Image.GetPixelFormatSize(bmp.PixelFormat) * bmp.Width;
                var row = new byte[(bits + 7) / 8]; // without the padding at the end of a row, which is random
                using (var sha = SHA256.Create())
                {
                    for (int y = 0; y < bmp.Height; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                        sha.TransformBlock(row, 0, row.Length, null, 0);
                    }
                    sha.TransformFinalBlock(row, 0, 0);
                    return $"图像 {bmp.Width}×{bmp.Height} {bmp.PixelFormat} {BitConverter.ToString(sha.Hash, 0, 8).Replace("-", "").ToLowerInvariant()}";
                }
            }
            finally { bmp.UnlockBits(data); }
        }
#endif

        /// <summary>A file as the kind of value that the input takes: its path, or an image of the SDK.</summary>
        /// <exception cref="InvalidDataException">There is no way to turn the file into that.</exception>
        public static object FromFile(string path, Type declared, object current)
        {
            if (declared == typeof(string) || current is string) return path;
#if NETFRAMEWORK
            var types = new[] { current?.GetType(), declared }.Where(t => t != null).ToList();
            System.Drawing.Bitmap bmp;
            try { bmp = new System.Drawing.Bitmap(path); }
            catch (Exception ex) { throw new InvalidDataException($"图像打不开：{path}（{ex.Message}）"); }
            if (types.Any(t => t.IsInstanceOfType(bmp) && t != typeof(object))) return bmp;
            foreach (var t in types.Where(t => !t.IsAbstract && !t.IsInterface))
            {
                var ctor = t.GetConstructor(new[] { typeof(System.Drawing.Bitmap) }) ?? t.GetConstructor(new[] { typeof(System.Drawing.Image) });
                if (ctor == null) continue;
                try { return ctor.Invoke(new object[] { bmp }); }
                catch (TargetInvocationException ex) { throw new InvalidDataException($"图像不能转成 {t.Name}：{ex.InnerException?.Message}"); }
                finally { bmp.Dispose(); }
            }
            bmp.Dispose();
#endif
            throw new InvalidDataException($"不知道怎么把文件转成 {(current?.GetType() ?? declared)?.Name ?? "这个输入"}。{(current == null ? "请先在工程里给这个输入放一张图再保存；" : "")}或者改用工具上填写文件路径的属性。");
        }

        /// <exception cref="InvalidDataException">The text does not fit the type.</exception>
        public static object FromText(string text, Type declared, object current)
        {
            var t = current != null && (declared == null || declared == typeof(object) || declared.IsInterface) ? current.GetType() : declared ?? typeof(string);
            t = Nullable.GetUnderlyingType(t) ?? t;
            try
            {
                return t == typeof(string) || t == typeof(object) ? text : t.IsEnum ? Enum.Parse(t, text, true) : Convert.ChangeType(text, t, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException || ex is ArgumentException)
            {
                throw new InvalidDataException($"“{text}”不能转成 {t.Name}");
            }
        }
    }
}
