using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace NpcNavigator;

internal sealed record PinyinKeys(string Full, string Initials, string[] CharInitials);

/// <summary>
/// 零依赖汉字拼音转换工具，内嵌由 mozillazg/pinyin-data (MIT) 生成的 U+4E00..U+9FA5 紧凑词表。
/// </summary>
internal static class PinyinHelper
{
    private const int CjkStart = 0x4E00;
    private const int CjkEnd = 0x9FA5;
    private const int CjkCount = CjkEnd - CjkStart + 1;
    private const string ResourceName = "NpcNavigator.Resources.pinyin.bin";

    private static readonly object LoadLock = new();
    private static bool loaded;
    private static string[] syllables = [];
    private static ushort[] primaryIds = [];
    private static Dictionary<int, string>? extraInitials;

    private static readonly Dictionary<string, PinyinKeys> Cache = new(StringComparer.Ordinal);
    private static readonly PinyinKeys EmptyKeys = new(string.Empty, string.Empty, []);

    internal static PinyinKeys GetKeys(string normalizedText)
    {
        if (string.IsNullOrEmpty(normalizedText))
            return EmptyKeys;

        EnsureLoaded();

        if (Cache.TryGetValue(normalizedText, out var cached))
            return cached;

        var full = new StringBuilder(normalizedText.Length * 3);
        var initials = new StringBuilder(normalizedText.Length);
        var charInitials = new List<string>(normalizedText.Length);

        foreach (var ch in normalizedText)
        {
            if (ch is >= (char)CjkStart and <= (char)CjkEnd)
            {
                var idx = ch - CjkStart;
                var id = primaryIds[idx];
                if (id > 0 && id <= syllables.Length)
                {
                    var syl = syllables[id - 1];
                    full.Append(syl);
                    initials.Append(syl[0]);

                    if (extraInitials != null && extraInitials.TryGetValue(idx, out var extra))
                        charInitials.Add(syl[0] + extra);
                    else
                        charInitials.Add(syl[0].ToString());
                    continue;
                }
            }

            if (char.IsAsciiLetterOrDigit(ch))
            {
                var lower = char.ToLowerInvariant(ch);
                full.Append(lower);
                initials.Append(lower);
                charInitials.Add(lower.ToString());
            }
        }

        var result = new PinyinKeys(full.ToString(), initials.ToString(), [.. charInitials]);
        if (Cache.Count > 4096)
            Cache.Clear();
        Cache[normalizedText] = result;
        return result;
    }

    internal static string NormalizeQueryPinyin(string term)
    {
        if (term.IndexOf('v') < 0)
            return term;

        // 常见键盘输入习惯：lv/nv/jv/qv/xv/yv 映射为 lu/nu/ju/qu/xu/yu
        return term
            .Replace("lv", "lu", StringComparison.Ordinal)
            .Replace("nv", "nu", StringComparison.Ordinal)
            .Replace("jv", "ju", StringComparison.Ordinal)
            .Replace("qv", "qu", StringComparison.Ordinal)
            .Replace("xv", "xu", StringComparison.Ordinal)
            .Replace("yv", "yu", StringComparison.Ordinal);
    }

    internal static bool IsAsciiLetters(string s)
    {
        if (s.Length == 0)
            return false;

        foreach (var ch in s)
        {
            if (ch is < 'a' or > 'z')
                return false;
        }
        return true;
    }

    private static void EnsureLoaded()
    {
        if (loaded)
            return;

        lock (LoadLock)
        {
            if (loaded)
                return;

            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using var stream = asm.GetManifestResourceStream(ResourceName);
                if (stream == null)
                {
                    loaded = true;
                    return;
                }

                using var gz = new GZipStream(stream, CompressionMode.Decompress);
                using var br = new BinaryReader(gz, Encoding.ASCII);

                var sylCount = br.ReadUInt16();
                var loadedSyllables = new string[sylCount];
                for (var i = 0; i < sylCount; i++)
                {
                    var len = br.ReadByte();
                    loadedSyllables[i] = Encoding.ASCII.GetString(br.ReadBytes(len));
                }

                var ids = new ushort[CjkCount];
                for (var i = 0; i < CjkCount; i++)
                    ids[i] = br.ReadUInt16();

                var extraCount = br.ReadUInt16();
                var extras = new Dictionary<int, string>(extraCount);
                for (var i = 0; i < extraCount; i++)
                {
                    var offset = br.ReadUInt16();
                    var secCount = br.ReadByte();
                    var chars = new char[secCount];
                    var written = 0;
                    for (var j = 0; j < secCount; j++)
                    {
                        var sid = br.ReadUInt16();
                        if (sid > 0 && sid <= sylCount)
                            chars[written++] = loadedSyllables[sid - 1][0];
                    }

                    if (written > 0)
                        extras[offset] = new string(chars, 0, written);
                }

                syllables = loadedSyllables;
                primaryIds = ids;
                extraInitials = extras;
            }
            catch
            {
                // 词表加载异常时回退为空表，不影响基础文本搜索
                syllables = [];
                primaryIds = [];
                extraInitials = null;
            }
            finally
            {
                loaded = true;
            }
        }
    }
}
