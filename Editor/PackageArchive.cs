using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace UpmBridge.Editor
{
    internal static class PackageArchive
    {
        private const int BlockSize = 512;
        private const int MaximumExtendedHeaderSize = 1024 * 1024;

        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly string[] HashAlgorithms = { "sha512", "sha384", "sha256", "sha1" };
        private static readonly Regex ReservedFileName = new Regex(
            @"\A(?:con|prn|aux|nul|conin\$|conout\$|(?:com|lpt)[1-9¹²³])(?:\.|\z)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static void Verify(string archive, RegistryVersion version)
        {
            using (FileStream stream = File.OpenRead(archive))
            {
                foreach (string algorithm in HashAlgorithms)
                {
                    string prefix = algorithm + "-";
                    string[] matches = (version.Integrity ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                        .Where(value => value.StartsWith(prefix, StringComparison.Ordinal))
                        .ToArray();
                    if (matches.Length == 0)
                        continue;

                    using (HashAlgorithm hash = CreateHash(algorithm))
                    {
                        string actual = prefix + Convert.ToBase64String(hash.ComputeHash(stream));
                        if (!matches.Contains(actual, StringComparer.Ordinal))
                            throw new InvalidDataException($"{version.Manifest.Name} 的归档完整性校验失败。");

                        return;
                    }
                }

                if (!string.IsNullOrEmpty(version.ShaSum))
                {
                    using (SHA1 hash = SHA1.Create())
                    {
                        string actual = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
                        if (actual.Equals(version.ShaSum, StringComparison.OrdinalIgnoreCase))
                            return;
                    }

                    throw new InvalidDataException($"{version.Manifest.Name} 的归档 SHA-1 校验失败。");
                }
            }

            throw new InvalidDataException($"{version.Manifest.Name} 缺少可用的归档校验值。");
        }

        internal static void Extract(string archive, string destination, CancellationToken token)
        {
            Directory.CreateDirectory(destination);
            var header = new byte[BlockSize];
            var buffer = new byte[81920];
            string pendingPath = null;

            using (FileStream file = File.OpenRead(archive))
            using (var stream = new GZipStream(file, CompressionMode.Decompress))
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    ReadExactly(stream, header, header.Length);
                    if (header.All(value => value == 0))
                        break;

                    ValidateHeader(header);
                    long size = ReadOctal(header, 124, 12);
                    byte type = header[156];
                    if (type == 'x' || type == 'L')
                    {
                        if (size > MaximumExtendedHeaderSize)
                            throw new InvalidDataException("归档的扩展头过大。");

                        var data = new byte[(int)size];
                        ReadExactly(stream, data, data.Length);
                        string extendedPath = type == 'x' ? ReadPaxPath(data, size) : ReadText(data, 0, data.Length);
                        pendingPath = extendedPath ?? pendingPath;
                    }
                    else
                    {
                        string name = pendingPath ?? ReadEntryName(header);
                        pendingPath = null;
                        string path = GetOutputPath(destination, name, type == '5');
                        if (type == '5' && size == 0)
                        {
                            Directory.CreateDirectory(path);
                        }
                        else if (type == 0 || type == '0')
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(path));
                            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                                CopyEntry(stream, output, buffer, size, token);
                        }
                        else
                        {
                            throw new InvalidDataException($"归档包含不支持的条目类型（{name}）。");
                        }
                    }

                    int padding = (int)((BlockSize - size % BlockSize) % BlockSize);
                    ReadExactly(stream, buffer, padding);
                }
            }
        }

        private static HashAlgorithm CreateHash(string algorithm)
        {
            switch (algorithm)
            {
                case "sha512": return SHA512.Create();
                case "sha384": return SHA384.Create();
                case "sha256": return SHA256.Create();
                case "sha1": return SHA1.Create();
                default: throw new ArgumentException("未知的摘要算法。", nameof(algorithm));
            }
        }

        private static void ValidateHeader(byte[] header)
        {
            long expected = ReadOctal(header, 148, 8);
            int actual = 0;
            for (int index = 0; index < BlockSize; index++)
                actual += index >= 148 && index < 156 ? 32 : header[index];

            if (expected != actual)
                throw new InvalidDataException("归档的 tar 校验和无效。");
        }

        private static long ReadOctal(byte[] bytes, int start, int count)
        {
            string value = Encoding.ASCII.GetString(bytes, start, count).Trim('\0', ' ');
            long result = 0;
            foreach (char digit in value)
            {
                if (digit < '0' || digit > '7')
                    throw new InvalidDataException("归档的 tar 数值字段无效。");

                result = checked(result * 8 + digit - '0');
            }

            return result;
        }

        private static string ReadText(byte[] bytes, int start, int length)
        {
            int end = Array.IndexOf(bytes, (byte)0, start, length);
            return Utf8.GetString(bytes, start, end < 0 ? length : end - start);
        }

        private static string ReadEntryName(byte[] header)
        {
            string name = ReadText(header, 0, 100);
            if (ReadText(header, 257, 6) != "ustar")
                return name;

            string prefix = ReadText(header, 345, 155);
            return prefix.Length == 0 ? name : prefix + "/" + name;
        }

        private static string ReadPaxPath(byte[] bytes, long headerSize)
        {
            string path = null;
            int offset = 0;
            while (offset < bytes.Length)
            {
                int separator = Array.IndexOf(bytes, (byte)' ', offset);
                if (separator < 0 ||
                    !int.TryParse(Encoding.ASCII.GetString(bytes, offset, separator - offset),
                        NumberStyles.None, CultureInfo.InvariantCulture, out int length) ||
                    length <= separator - offset + 2 || length > bytes.Length - offset ||
                    bytes[offset + length - 1] != '\n')
                {
                    throw new InvalidDataException("归档的 PAX 扩展头无效。");
                }

                string record = Utf8.GetString(bytes, separator + 1, offset + length - separator - 2);
                if (record.StartsWith("path=", StringComparison.Ordinal))
                    path = record.Substring("path=".Length);
                if (record.StartsWith("size=", StringComparison.Ordinal))
                {
                    // 大文件长度仍需由实际 tar 条目头提供。
                    throw new InvalidDataException($"归档的 PAX 扩展头重写了文件长度（{headerSize} 字节扩展头）。");
                }

                offset += length;
            }

            return path;
        }

        private static string GetOutputPath(string root, string name, bool isDirectory)
        {
            if (isDirectory && (name == "package" || name == "package/"))
                return root;

            if (!name.StartsWith("package/", StringComparison.Ordinal))
                throw new InvalidDataException($"归档条目不在 package 目录内（{name}）。");

            string relative = name.Substring("package/".Length);
            if (isDirectory && relative.EndsWith("/", StringComparison.Ordinal))
                relative = relative.Substring(0, relative.Length - 1);

            string path = root;
            foreach (string segment in relative.Split('/'))
            {
                if (segment.Length == 0 || segment == "." || segment == ".." ||
                    segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal) ||
                    segment.Equals(".git", StringComparison.OrdinalIgnoreCase) || ReservedFileName.IsMatch(segment) ||
                    segment.IndexOfAny(new[] { '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 ||
                    segment.Any(char.IsControl))
                {
                    throw new InvalidDataException($"归档路径无效（{name}）。");
                }

                path = Path.Combine(path, segment);
            }

            return path;
        }

        private static void CopyEntry(Stream source, Stream output, byte[] buffer, long remaining, CancellationToken token)
        {
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, remaining);
                ReadExactly(source, buffer, count);
                output.Write(buffer, 0, count);
                remaining -= count;
            }
        }

        private static void ReadExactly(Stream source, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = source.Read(buffer, offset, count - offset);
                if (read == 0)
                    throw new EndOfStreamException("归档提前结束。");

                offset += read;
            }
        }
    }
}
