using System.Text;

namespace NaciroMusic.Gui;

public sealed class QuickError : Exception
{
    public QuickError(string message) : base(message) { }
}

/// <summary>「快速选中」的序号表达式。报错文案逐字对齐产品要求，能定位到字符/段。</summary>
public static class QuickSelect
{
    private static readonly HashSet<char> Allowed = new("0123456789,-");

    private static readonly Dictionary<char, string> Lookalike = new()
    {
        ['，'] = "这是全角逗号，分段请用半角的 ,",
        ['、'] = "这是顿号，分段请用半角的 ,",
        ['；'] = "这是分号，分段请用半角的 ,",
        ['。'] = "这是句号，分段请用半角的 ,",
        ['—'] = "这是破折号，范围请用半角的 -",
        ['－'] = "这是全角的减号，范围请用半角的 -",
        ['~'] = "不支持 ~，范围请写成 10-20",
        ['～'] = "不支持 ～，范围请写成 10-20"
    };

    public static List<(int lo, int hi)> Parse(string text, int total = 0)
    {
        var s = text ?? "";
        if (string.IsNullOrEmpty(s)) throw new QuickError("先输入序号，比如 10-20,50-100");
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (Allowed.Contains(ch)) continue;
            if (ch is ' ' or '\t' or '\u3000') throw new QuickError($"第 {i + 1} 个字符是空格，格式里不能有空格");
            if (Lookalike.TryGetValue(ch, out var hint))
                throw new QuickError($"第 {i + 1} 个字符「{ch}」不能用：{hint}");
            throw new QuickError($"第 {i + 1} 个字符「{ch}」不能用，只能是数字、- 和 ,");
        }
        var parts = s.Split(',');
        var emptyIndex = Array.FindIndex(parts, p => p.Length == 0);
        if (emptyIndex >= 0) throw new QuickError($"第 {emptyIndex + 1} 段是空的，逗号前后、开头结尾都不能空着");

        var spans = new List<(int lo, int hi)>();
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p.Count(c => c == '-') > 1)
                throw new QuickError($"第 {i + 1} 段「{p}」里不止一个 -，一段只能写 10-20 这样");
            string head, tail;
            if (p.Contains('-'))
            {
                var pos = p.IndexOf('-');
                head = p[..pos]; tail = p[(pos + 1)..];
                if (string.IsNullOrEmpty(head) || string.IsNullOrEmpty(tail))
                    throw new QuickError($"第 {i + 1} 段「{p}」的 - 两边都要有数字");
            }
            else head = tail = p;
            var lo = int.Parse(head);
            var hi = int.Parse(tail);
            if (lo < 1 || hi < 1) throw new QuickError($"第 {i + 1} 段「{p}」：序号从 1 开始，不能是 0");
            if (hi < lo) throw new QuickError($"第 {i + 1} 段「{p}」起点比终点大，应该写成 {hi}-{lo}");
            if (total > 0 && hi > total) throw new QuickError($"第 {i + 1} 段「{p}」超出范围，这个歌单一共 {total} 首");
            spans.Add((lo, hi));
        }
        return Merge(spans);
    }

    public static List<(int lo, int hi)> Merge(IEnumerable<(int lo, int hi)> spans)
    {
        var result = new List<(int lo, int hi)>();
        foreach (var (lo, hi) in spans.OrderBy(s => s.lo).ThenBy(s => s.hi))
        {
            if (result.Count > 0 && lo <= result[^1].hi + 1)
                result[^1] = (result[^1].lo, Math.Max(result[^1].hi, hi));
            else result.Add((lo, hi));
        }
        return result;
    }

    public static IEnumerable<int> Expand(IEnumerable<(int lo, int hi)> spans)
    {
        foreach (var (lo, hi) in spans)
            for (var i = lo; i <= hi; i++) yield return i;
    }

    public static int Count(IEnumerable<(int lo, int hi)> spans) => spans.Sum(s => s.hi - s.lo + 1);

    public static string Describe(IEnumerable<(int lo, int hi)> spans)
        => string.Join("、", spans.Select(s => s.lo == s.hi ? $"{s.lo}" : $"{s.lo}-{s.hi}"));
}
