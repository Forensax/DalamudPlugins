namespace NpcNavigator;

internal static class FuzzyMatcher
{
    /// <summary>
    /// 计算查询词对 NPC/互动点（名称 + 称号）的模糊匹配得分；0 表示不匹配。
    /// 支持多词空格分隔（AND）、忽略常见标点、全拼、拼音缩写（含多音字）、子序列跳跃匹配与 3 字及以上单字容错。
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

        PinyinKeys? pyName = null;
        PinyinKeys? pyTitle = null;
        PinyinKeys? pyCombined = null;

        var totalScore = 0;
        foreach (var rawTerm in terms)
        {
            var term = Normalize(rawTerm);
            if (term.Length == 0)
                continue;

            var termScore = ScoreTerm(
                term,
                normName,
                normTitle,
                normCombined,
                ref pyName,
                ref pyTitle,
                ref pyCombined);
            if (termScore <= 0)
                return 0;

            totalScore += termScore;
        }

        return totalScore;
    }

    private static int ScoreTerm(
        string term,
        string normName,
        string normTitle,
        string normCombined,
        ref PinyinKeys? pyName,
        ref PinyinKeys? pyTitle,
        ref PinyinKeys? pyCombined)
    {
        // 1. 原文精确匹配
        if (normName.Equals(term, StringComparison.Ordinal))
            return 1000;
        if (normTitle.Length > 0 && normTitle.Equals(term, StringComparison.Ordinal))
            return 900;

        // 2. 原文前缀匹配
        if (normName.StartsWith(term, StringComparison.Ordinal))
            return 800 - Math.Min(normName.Length - term.Length, 100);
        if (normTitle.Length > 0 && normTitle.StartsWith(term, StringComparison.Ordinal))
            return 720 - Math.Min(normTitle.Length - term.Length, 100);

        // 3. 原文子串匹配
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

        // 4. 拼音全拼与缩写匹配（仅当查询词为纯 ASCII 字母）
        if (PinyinHelper.IsAsciiLetters(term))
        {
            pyName ??= PinyinHelper.GetKeys(normName);
            if (normTitle.Length > 0)
            {
                pyTitle ??= PinyinHelper.GetKeys(normTitle);
                pyCombined ??= CombineKeys(pyName, pyTitle);
            }
            else
            {
                pyCombined ??= pyName;
            }

            var pyScore = ScorePinyin(term, pyName, pyTitle, pyCombined);
            if (pyScore > 0)
                return pyScore;
        }

        // 5. 原文子序列跳跃模糊匹配（例如「塔露」命中「塔塔露」、「猫像」命中「猫的石像」）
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

        // 6. 单字符容错（仅对 3 字及以上查询词启用，避免 2 字词误匹配）
        if (term.Length >= 3)
        {
            if (ContainsWithOneSubstitution(term, normName))
                return 180;
            if (normTitle.Length > 0 && ContainsWithOneSubstitution(term, normTitle))
                return 150;
        }

        return 0;
    }

    private static int ScorePinyin(string term, PinyinKeys pyName, PinyinKeys? pyTitle, PinyinKeys pyCombined)
    {
        var fullTerm = PinyinHelper.NormalizeQueryPinyin(term);
        var best = 0;

        // 4.1 精确全拼 / 精确缩写
        if (pyName.Full.Equals(fullTerm, StringComparison.Ordinal))
            best = Math.Max(best, 880);
        if (pyName.Initials.Equals(term, StringComparison.Ordinal) || EqualsCharInitials(term, pyName.CharInitials))
            best = Math.Max(best, 860);

        if (pyTitle != null)
        {
            if (pyTitle.Full.Equals(fullTerm, StringComparison.Ordinal))
                best = Math.Max(best, 840);
            if (pyTitle.Initials.Equals(term, StringComparison.Ordinal) || EqualsCharInitials(term, pyTitle.CharInitials))
                best = Math.Max(best, 820);
        }

        if (best > 0)
            return best;

        // 4.2 前缀匹配（缩写 / 全拼）
        if (StartsWithCharInitials(term, pyName.CharInitials))
            best = Math.Max(best, 740 - Math.Min(pyName.CharInitials.Length - term.Length, 80));
        if (pyName.Full.StartsWith(fullTerm, StringComparison.Ordinal))
            best = Math.Max(best, 700 - Math.Min(pyName.Full.Length - fullTerm.Length, 80));

        if (pyTitle != null)
        {
            if (StartsWithCharInitials(term, pyTitle.CharInitials))
                best = Math.Max(best, 680 - Math.Min(pyTitle.CharInitials.Length - term.Length, 80));
            if (pyTitle.Full.StartsWith(fullTerm, StringComparison.Ordinal))
                best = Math.Max(best, 640 - Math.Min(pyTitle.Full.Length - fullTerm.Length, 80));
        }

        if (best > 0)
            return best;

        // 4.3 子串匹配（缩写 / 全拼）
        var nameInitIdx = IndexOfCharInitials(term, pyName.CharInitials);
        if (nameInitIdx >= 0)
            best = Math.Max(best, 520 - Math.Min(nameInitIdx * 4, 100));

        var nameFullIdx = pyName.Full.IndexOf(fullTerm, StringComparison.Ordinal);
        if (nameFullIdx >= 0)
            best = Math.Max(best, 460 - Math.Min(nameFullIdx * 2, 100));

        if (pyTitle != null)
        {
            var titleInitIdx = IndexOfCharInitials(term, pyTitle.CharInitials);
            if (titleInitIdx >= 0)
                best = Math.Max(best, 480 - Math.Min(titleInitIdx * 4, 100));

            var titleFullIdx = pyTitle.Full.IndexOf(fullTerm, StringComparison.Ordinal);
            if (titleFullIdx >= 0)
                best = Math.Max(best, 420 - Math.Min(titleFullIdx * 2, 100));

            var combInitIdx = IndexOfCharInitials(term, pyCombined.CharInitials);
            if (combInitIdx >= 0)
                best = Math.Max(best, 440 - Math.Min(combInitIdx * 3, 100));

            var combFullIdx = pyCombined.Full.IndexOf(fullTerm, StringComparison.Ordinal);
            if (combFullIdx >= 0)
                best = Math.Max(best, 380 - Math.Min(combFullIdx, 80));
        }

        if (best > 0)
            return best;

        // 4.4 缩写子序列跳跃（仅 >= 2 字母，避免单字母过噪；如「ssx」命中「水蛇的石像」）
        if (term.Length >= 2)
        {
            var subNameInit = ScoreCharInitialSubsequence(term, pyName.CharInitials);
            if (subNameInit > 0)
                return 310 + subNameInit;

            if (pyTitle != null)
            {
                var subTitleInit = ScoreCharInitialSubsequence(term, pyTitle.CharInitials);
                if (subTitleInit > 0)
                    return 270 + subTitleInit;

                var subCombInit = ScoreCharInitialSubsequence(term, pyCombined.CharInitials);
                if (subCombInit > 0)
                    return 230 + subCombInit;
            }
        }

        return 0;
    }

    private static PinyinKeys CombineKeys(PinyinKeys a, PinyinKeys b)
    {
        var combinedChars = new string[a.CharInitials.Length + b.CharInitials.Length];
        Array.Copy(a.CharInitials, 0, combinedChars, 0, a.CharInitials.Length);
        Array.Copy(b.CharInitials, 0, combinedChars, a.CharInitials.Length, b.CharInitials.Length);
        return new PinyinKeys(a.Full + b.Full, a.Initials + b.Initials, combinedChars);
    }

    private static bool EqualsCharInitials(string term, string[] charInitials)
    {
        if (term.Length != charInitials.Length)
            return false;

        for (var i = 0; i < term.Length; i++)
        {
            if (charInitials[i].IndexOf(term[i]) < 0)
                return false;
        }
        return true;
    }

    private static bool StartsWithCharInitials(string term, string[] charInitials)
    {
        if (charInitials.Length < term.Length)
            return false;

        for (var i = 0; i < term.Length; i++)
        {
            if (charInitials[i].IndexOf(term[i]) < 0)
                return false;
        }
        return true;
    }

    private static int IndexOfCharInitials(string term, string[] charInitials)
    {
        if (term.Length == 0 || charInitials.Length < term.Length)
            return -1;

        var maxStart = charInitials.Length - term.Length;
        for (var start = 0; start <= maxStart; start++)
        {
            var matched = true;
            for (var i = 0; i < term.Length; i++)
            {
                if (charInitials[start + i].IndexOf(term[i]) < 0)
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
                return start;
        }

        return -1;
    }

    private static int ScoreCharInitialSubsequence(string term, string[] charInitials)
    {
        if (term.Length == 0 || charInitials.Length < term.Length)
            return 0;

        var ti = 0;
        var firstMatch = -1;
        var lastMatch = -1;
        var consecutive = 0;
        var prevMatch = -2;

        for (var i = 0; i < charInitials.Length && ti < term.Length; i++)
        {
            if (charInitials[i].IndexOf(term[ti]) < 0)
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
