namespace NpcNavigator;

internal static class FuzzyMatcher
{
    /// <summary>
    /// 计算查询词对 NPC/互动点（名称 + 称号）的模糊匹配得分；0 表示不匹配。
    /// 支持多词空格分隔（AND）、忽略常见标点、子序列跳跃匹配与 3 字及以上单字容错。
    /// </summary>
    internal static int Score(string query, string name, string title)
    {
        var trimmed = query.Trim();
        if (trimmed.Length == 0)
            return 1;

        var terms = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0)
            return 1;

        var normName = Normalize(name);
        var normTitle = Normalize(title);
        var normCombined = normTitle.Length > 0 ? normName + normTitle : normName;

        var totalScore = 0;
        foreach (var rawTerm in terms)
        {
            var term = Normalize(rawTerm);
            if (term.Length == 0)
                continue;

            var termScore = ScoreTerm(term, normName, normTitle, normCombined);
            if (termScore <= 0)
                return 0;

            totalScore += termScore;
        }

        return totalScore;
    }

    private static int ScoreTerm(string term, string normName, string normTitle, string normCombined)
    {
        // 1. 精确匹配
        if (normName.Equals(term, StringComparison.Ordinal))
            return 1000;
        if (normTitle.Length > 0 && normTitle.Equals(term, StringComparison.Ordinal))
            return 900;

        // 2. 前缀匹配
        if (normName.StartsWith(term, StringComparison.Ordinal))
            return 800 - Math.Min(normName.Length - term.Length, 100);
        if (normTitle.Length > 0 && normTitle.StartsWith(term, StringComparison.Ordinal))
            return 720 - Math.Min(normTitle.Length - term.Length, 100);

        // 3. 子串匹配
        var nameIdx = normName.IndexOf(term, StringComparison.Ordinal);
        if (nameIdx >= 0)
            return 620 - Math.Min(nameIdx * 4 + (normName.Length - term.Length), 120);

        if (normTitle.Length > 0)
        {
            var titleIdx = normTitle.IndexOf(term, StringComparison.Ordinal);
            if (titleIdx >= 0)
                return 560 - Math.Min(titleIdx * 4 + (normTitle.Length - term.Length), 120);

            var combinedIdx = normCombined.IndexOf(term, StringComparison.Ordinal);
            if (combinedIdx >= 0)
                return 500 - Math.Min(combinedIdx * 2, 100);
        }

        // 4. 子序列跳跃模糊匹配（例如「塔露」命中「塔塔露」、「猫像」命中「猫的石像」）
        var subName = ScoreSubsequence(term, normName);
        if (subName > 0)
            return 320 + subName;

        if (normTitle.Length > 0)
        {
            var subTitle = ScoreSubsequence(term, normTitle);
            if (subTitle > 0)
                return 280 + subTitle;

            var subCombined = ScoreSubsequence(term, normCombined);
            if (subCombined > 0)
                return 240 + subCombined;
        }

        // 5. 单字符容错（仅对 3 字及以上查询词启用，避免 2 字词误匹配）
        if (term.Length >= 3)
        {
            if (ContainsWithOneSubstitution(term, normName))
                return 180;
            if (normTitle.Length > 0 && ContainsWithOneSubstitution(term, normTitle))
                return 150;
        }

        return 0;
    }

    private static int ScoreSubsequence(string term, string target)
    {
        if (term.Length == 0 || target.Length < term.Length)
            return 0;

        var ti = 0;
        var firstMatch = -1;
        var lastMatch = -1;
        var consecutive = 0;
        var prevMatch = -2;

        for (var i = 0; i < target.Length && ti < term.Length; i++)
        {
            if (target[i] != term[ti])
                continue;

            if (firstMatch < 0)
                firstMatch = i;
            if (i == prevMatch + 1)
                consecutive++;

            prevMatch = i;
            lastMatch = i;
            ti++;
        }

        if (ti < term.Length)
            return 0;

        var span = lastMatch - firstMatch + 1;
        var extra = span - term.Length;
        var bonus = 40 + consecutive * 12;
        if (firstMatch == 0)
            bonus += 15;

        return Math.Max(1, bonus - extra * 3);
    }

    private static bool ContainsWithOneSubstitution(string term, string target)
    {
        if (target.Length < term.Length)
            return false;

        var maxStart = target.Length - term.Length;
        for (var start = 0; start <= maxStart; start++)
        {
            var mismatch = 0;
            for (var i = 0; i < term.Length; i++)
            {
                if (target[start + i] != term[i] && ++mismatch > 1)
                    break;
            }

            if (mismatch <= 1)
                return true;
        }

        return false;
    }

    private static string Normalize(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        Span<char> buffer = input.Length <= 128 ? stackalloc char[input.Length] : new char[input.Length];
        var len = 0;
        foreach (var ch in input)
        {
            if (IsIgnoredSeparator(ch))
                continue;

            buffer[len++] = char.ToLowerInvariant(ch);
        }

        return len == 0 ? string.Empty : new string(buffer[..len]);
    }

    private static bool IsIgnoredSeparator(char ch) =>
        char.IsWhiteSpace(ch) || ch is '·' or '・' or '•' or '‧' or '-' or '_' or '<' or '>' or '《' or '》' or '«' or '»';
}
