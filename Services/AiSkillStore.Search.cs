// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services;

/// <summary>GitHub 上搜到的一个候选技能仓库：匹配度已排好序，附带是否含 SKILL.md 与技能所在目录。</summary>
public sealed record AiSkillSearchHit(
    string Repo,
    string Url,
    string Description,
    int Stars,
    string UpdatedAt,
    bool? HasSkill,
    IReadOnlyList<string> SkillPaths,
    int Score);

/// <summary>一次技能搜索的结果：Ok=false 时 Error 是给用户看的原因；Keywords 是实际用于搜索的英文关键词。</summary>
public sealed record AiSkillSearchResult(bool Ok, string Error, string Keywords, IReadOnlyList<AiSkillSearchHit> Hits)
{
    public static AiSkillSearchResult Fail(string error) => new(false, error, "", []);
}

/// <summary>搜索阶段用的仓库原始信息。</summary>
internal sealed class AiSkillRepoCandidate
{
    public required string FullName { get; init; }
    public required string Owner { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public int Stars { get; init; }
    public DateTime PushedAt { get; init; }
    public IReadOnlyList<string> Topics { get; init; } = [];
    public string DefaultBranch { get; init; } = "";
    public bool Archived { get; init; }
    public bool? HasSkill { get; set; }
    public IReadOnlyList<string> SkillPaths { get; set; } = [];
    public double Score { get; set; }
}

/// <summary>
/// 技能仓库搜索：用户只说中文技能名（如「小米中枢网关极客版CLI」）时，先用内置词表把中文转成适合 GitHub 搜索的英文关键词，
/// 同时保留中文原词两路搜；结果按「仓库名 / 简介 / 标签命中多少关键词、是不是带 SKILL.md 的技能仓库、热度与新鲜度」重新排序，
/// 再逐个确认仓库里有没有 SKILL.md 与技能所在目录，让模型直接拿最匹配的仓库去 install_skill 验证安装。
/// </summary>
public static partial class AiSkillStore
{
    private const int SearchPerPage = 10;
    private const int SearchMaxRequests = 4;
    private const int SearchVerifyTop = 6;

    /// <summary>中文词 → 英文搜索词（空格分隔多个词，空串表示修饰词直接丢掉）。按词条长度从长到短匹配。</summary>
    private static readonly (string Zh, string En)[] SkillKeywordDict = BuildKeywordDict();

    private static readonly HashSet<string> KeywordNoise = new(StringComparer.OrdinalIgnoreCase)
    {
        "skill", "skills", "github", "repo", "repository", "install", "verify", "search", "find",
        "the", "a", "an", "of", "for", "and", "or", "to", "in", "on", "with", "from", "is", "are",
        "please", "help", "me", "my", "skillname",
    };

    private static readonly Regex LeadingInstructionRegex = new(
        @"^\s*(请|帮我|帮忙|给我)?\s*(在\s*github\s*(上|中|里)?\s*)?(查找|搜索|搜一搜|搜一下|找一下|安装|找|搜|装)\s*(一下)?\s*(一个|个)?\s*(技能|skill|skills)?\s*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TrailingInstructionRegex = new(
        @"\s*(验证是否可用|验证|是否可用|能不能用|并安装|安装|可用|技能|skill|skills|仓库|项目)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static (string Zh, string En)[] BuildKeywordDict()
    {
        // 常见智能家居 / 办公 / 开发词，够把中文需求翻成能在 GitHub 命中的英文词；没有命中的中文词会原样拿去搜第二路
        var raw = new (string Zh, string En)[]
        {
            ("小米中枢网关", "xiaomi central hub gateway"),
            ("中枢网关", "central hub gateway"),
            ("小米", "xiaomi"),
            ("米家", "mijia"),
            ("小爱同学", "xiaoai"),
            ("小爱", "xiaoai"),
            ("中枢", "hub"),
            ("网关", "gateway"),
            ("极客版", ""),
            ("极客", "geek"),
            ("智能家居", "smart home"),
            ("智能", "smart"),
            ("家居", "home"),
            ("家庭", "home"),
            ("路由器", "router"),
            ("路由", "router"),
            ("摄像头", "camera"),
            ("相机", "camera"),
            ("空调", "air conditioner"),
            ("窗帘", "curtain"),
            ("灯光", "light"),
            ("灯具", "light"),
            ("灯", "light"),
            ("插座", "socket"),
            ("开关", "switch"),
            ("传感器", "sensor"),
            ("扫地机器人", "robot vacuum"),
            ("扫地机", "robot vacuum"),
            ("洗衣机", "washing machine"),
            ("冰箱", "fridge"),
            ("电视", "tv"),
            ("音箱", "speaker"),
            ("天气", "weather"),
            ("翻译", "translate"),
            ("文档处理", "document"),
            ("文档", "document"),
            ("表格", "spreadsheet excel"),
            ("幻灯片", "slides ppt"),
            ("演示", "slides"),
            ("图片", "image"),
            ("图像", "image"),
            ("视频", "video"),
            ("音频", "audio"),
            ("音乐", "music"),
            ("语音", "voice"),
            ("代码", "code"),
            ("编程", "coding"),
            ("网页", "web"),
            ("浏览器", "browser"),
            ("数据库", "database"),
            ("爬虫", "crawler"),
            ("搜索", "search"),
            ("邮件", "email"),
            ("笔记", "notes"),
            ("日历", "calendar"),
            ("提醒", "reminder"),
            ("文件", "file"),
            ("系统", "system"),
            ("工具包", "toolkit"),
            ("工具", "tool"),
            ("命令行", "cli"),
            ("终端", "terminal"),
            ("自动化", "automation"),
            ("规则", "rule"),
            ("助手", "assistant"),
            ("智能体", "agent"),
            ("代理", "agent"),
            ("模型", "model"),
            ("提示词", "prompt"),
            ("技能", ""),
            ("插件", "plugin"),
            ("接口", "api"),
            ("服务器", "server"),
            ("部署", "deploy"),
            ("脚本", "script"),
            ("应用", "app"),
            ("桌面", "desktop"),
            ("手机", "mobile"),
            ("安卓", "android"),
            ("苹果", "apple"),
            ("电脑", "pc"),
            ("网络", "network"),
            ("安全", "security"),
            ("数据分析", "data analysis"),
            ("可视化", "visualization"),
            ("图表", "chart"),
            ("财务", "finance"),
            ("股票", "stock"),
            ("新闻", "news"),
            ("阅读", "reader"),
            ("写作", "writing"),
        };
        return raw.OrderByDescending(p => p.Zh.Length).ToArray();
    }

    /// <summary>
    /// 把用户的中文需求拆成英文搜索词與剩下的中文片段：
    /// keywords（模型翻好的英文）优先；没给就用内置词表逐词翻译，翻不出来的中文片段原样留作中文搜索。
    /// </summary>
    internal static void ExtractSearchTerms(string? query, string? keywords,
        out List<string> enTerms, out List<string> zhChunks, out string cleanedQuery)
    {
        var cleaned = CleanQuery(query);
        cleanedQuery = cleaned;

        var keywordTerms = SplitKeywords(keywords);
        enTerms = new List<string>();
        if (keywordTerms.Count > 0) AddDistinct(enTerms, keywordTerms);
        else AddDistinct(enTerms, TranslateByDict(cleaned));

        // 中文原词单独当第二路：词表翻出来的英文不一定和仓库名完全一致，中文简介 / README 里的原词也经常能命中
        zhChunks = ExtractChineseRuns(cleaned);
    }

    /// <summary>只有英文关键词时的备用词表结果（模型给的关键词搜不到时拿它再搜一次）。</summary>
    internal static List<string> DictTerms(string? query)
    {
        var list = new List<string>();
        AddDistinct(list, TranslateByDict(CleanQuery(query)));
        return list;
    }

    /// <summary>把文字里连续 2 个以上的汉字片段抽出来（用于中文搜索路与中文命中打分）。</summary>
    internal static List<string> ExtractChineseRuns(string text)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(text)) return list;
        foreach (Match m in Regex.Matches(text, @"[\u4e00-\u9fff]{2,}"))
        {
            var run = m.Value;
            if (run.Length > 20) run = run[..20];
            if (!list.Contains(run, StringComparer.Ordinal)) list.Add(run);
        }
        return list;
    }

    private static string CleanQuery(string? query)
    {
        var text = (query ?? "").Trim();
        if (text.Length == 0) return "";
        // 去掉括号引号等标点，换成空格
        text = Regex.Replace(text, @"[【】\[\]「」『』《》〈〉()（）{}""'`‘’“”·,，。.、;；:：!！?？_/\\|]+", " ");
        text = Regex.Replace(text, @"\s+", " ").Trim();
        // 只剥离开头的指令性动词和结尾的泛词（「验证是否可用并安装」「技能」），不能把「中枢网关」这类词里的字误删
        text = LeadingInstructionRegex.Replace(text, "", 1).Trim();
        string previous;
        do
        {
            previous = text;
            text = TrailingInstructionRegex.Replace(text, "").Trim();
        } while (text.Length > 0 && text != previous);
        text = Regex.Replace(text, @"\s+", " ").Trim().ToLowerInvariant();
        return text;
    }

    private static List<string> SplitKeywords(string? keywords)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(keywords)) return list;
        foreach (var part in Regex.Split(keywords.Trim().ToLowerInvariant(), @"[\s,，;；/|、]+"))
        {
            var t = part.Trim('"', '\'', '“', '”', '(', ')', '（', '）');
            if (t.Length < 2 || KeywordNoise.Contains(t)) continue;
            AddDistinct(list, [t]);
        }
        return list;
    }

    /// <summary>中文词表逐词翻译 + 英文单词原样保留，返回英文搜索词（丢弃纯修饰词）。</summary>
    private static List<string> TranslateByDict(string cleaned)
    {
        var en = new List<string>();
        var i = 0;
        while (i < cleaned.Length)
        {
            var ch = cleaned[i];
            if (ch < 128)
            {
                if (!char.IsLetterOrDigit(ch)) { i++; continue; }
                var start = i;
                while (i < cleaned.Length && cleaned[i] < 128 && (char.IsLetterOrDigit(cleaned[i]) || cleaned[i] is '-' or '_')) i++;
                var token = cleaned[start..i].Trim('-', '_').ToLowerInvariant();
                if (token.Length >= 2 && !KeywordNoise.Contains(token) && IsAsciiWord(token))
                    AddDistinct(en, [token]);
                continue;
            }

            // 汉字：按词表最长匹配
            var matched = false;
            foreach (var (zh, mapped) in SkillKeywordDict)
            {
                if (zh.Length == 0 || i + zh.Length > cleaned.Length) continue;
                if (string.CompareOrdinal(cleaned, i, zh, 0, zh.Length) != 0) continue;
                foreach (var part in mapped.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    AddDistinct(en, [part]);
                i += zh.Length;
                matched = true;
                break;
            }
            if (!matched) i++;
        }
        return en;
    }

    private static bool IsAsciiWord(string token)
    {
        foreach (var c in token)
            if (c >= 128) return false;
        return true;
    }

    private static void AddDistinct(List<string> list, IEnumerable<string> items)
    {
        foreach (var item in items)
        {
            if (item.Length == 0) continue;
            if (!list.Contains(item, StringComparer.OrdinalIgnoreCase)) list.Add(item);
        }
    }

    // ───────────────────────── 搜索入口 ─────────────────────────

    /// <summary>
    /// 在 GitHub 上搜索最匹配的技能仓库：中文需求自动转英文关键词（agent 没给 keywords 时用内置词表），
    /// 默认字段与中文原词各搜一路，再按匹配度排序并确认有没有 SKILL.md。只读，不写任何东西。
    /// </summary>
    public static async Task<AiSkillSearchResult> SearchGitHubAsync(
        string? query, string? keywords, int limit, CancellationToken ct = default)
    {
        var rawQuery = (query ?? "").Trim();
        var cleaned = CleanQuery(rawQuery);
        if (cleaned.Length == 0 && string.IsNullOrWhiteSpace(keywords))
            return AiSkillSearchResult.Fail("缺少搜索词（技能名称或中文需求）");

        limit = Math.Clamp(limit <= 0 ? 5 : limit, 1, 8);
        ExtractSearchTerms(rawQuery, keywords, out var enTerms, out var zhChunks, out cleaned);

        var dictTerms = enTerms.Count == 0 ? new List<string>() : DictTerms(rawQuery);
        var queries = BuildSearchQueries(enTerms, dictTerms, zhChunks, cleaned);
        if (queries.Count == 0) return AiSkillSearchResult.Fail("没从需求里找到可搜索的关键词，请换个说法");

        var candidates = new Dictionary<string, AiSkillRepoCandidate>(StringComparer.OrdinalIgnoreCase);
        var rateLimited = false;
        var lastError = "";
        var calls = 0;
        foreach (var q in queries)
        {
            if (calls >= SearchMaxRequests) break;
            if (candidates.Count >= SearchPerPage * 2) break;
            calls++;
            var (items, error, limited) = await SearchReposAsync(q, SearchPerPage, ct).ConfigureAwait(false);
            if (items is null)
            {
                lastError = error;
                if (limited) { rateLimited = true; break; }
                continue;
            }
            foreach (var item in items)
            {
                if (item.FullName.Length == 0) continue;
                candidates.TryAdd(item.FullName, item);
            }
        }

        if (candidates.Count == 0)
        {
            if (rateLimited)
                return AiSkillSearchResult.Fail("GitHub 搜索接口暂时被限流，请过一会儿再试，或直接把仓库链接发我");
            return AiSkillSearchResult.Fail(lastError.Length > 0
                ? $"搜索 GitHub 失败：{lastError}"
                : "GitHub 上没有搜到相关的仓库");
        }

        var scoringTerms = enTerms.Count > 0 ? enTerms : dictTerms;
        var ranked = candidates.Values
            .Select(c =>
            {
                c.Score = ScoreRepo(c, scoringTerms, zhChunks);
                return c;
            })
            .Where(c => c.Score > 0) // 只在 README 里蹭到词、名字与简介完全不沾边的噪声仓库直接丢掉
            .OrderByDescending(c => c.Score)
            .ToList();

        if (ranked.Count == 0)
            return AiSkillSearchResult.Fail("GitHub 上没有搜到相关的仓库");

        // 逐个确认仓库里有没有 SKILL.md 与技能目录，带技能的仓库优先
        foreach (var candidate in ranked.Take(SearchVerifyTop))
        {
            var (hasSkill, paths) = await ProbeRepoSkillsAsync(candidate, ct).ConfigureAwait(false);
            candidate.HasSkill = hasSkill;
            candidate.SkillPaths = paths;
            if (hasSkill == true) candidate.Score += 30;
            else if (hasSkill == false) candidate.Score -= 6;
        }

        var hits = ranked
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.Stars)
            .Take(limit)
            .Select(c => new AiSkillSearchHit(
                c.FullName,
                $"https://github.com/{c.FullName}",
                BriefSearchText(c.Description, 160),
                c.Stars,
                c.PushedAt > DateTime.MinValue ? c.PushedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "",
                c.HasSkill,
                c.SkillPaths,
                (int)Math.Round(c.Score)))
            .ToList();

        var usedKeywords = scoringTerms.Count > 0 ? string.Join(" ", scoringTerms) : "";
        return new AiSkillSearchResult(true, "", usedKeywords, hits);
    }

    private static List<string> BuildSearchQueries(IReadOnlyList<string> enTerms, IReadOnlyList<string> dictTerms,
        IReadOnlyList<string> zhChunks, string cleaned)
    {
        var list = new List<string>();
        void Add(string q)
        {
            q = Regex.Replace((q ?? "").Trim(), @"\s+", " ");
            if (q.Length == 0) return;
            if (!list.Contains(q, StringComparer.OrdinalIgnoreCase)) list.Add(q);
        }

        if (enTerms.Count > 0) Add(string.Join(" ", enTerms.Take(8)));
        if (zhChunks.Count > 0) Add(string.Join(" ", zhChunks.Take(6)));
        if (enTerms.Count > 3) Add(string.Join(" ", enTerms.Take(3)));
        if (dictTerms.Count > 0)
        {
            var dictQuery = string.Join(" ", dictTerms.Take(8));
            if (!list.Any(q => string.Equals(q, dictQuery, StringComparison.OrdinalIgnoreCase))) Add(dictQuery);
        }

        // 宽松兜底：连 README 一起搜（噪声大，但前面没命中时能捞到）
        var broadTerms = enTerms.Count > 0 ? enTerms : dictTerms;
        if (broadTerms.Count > 0) Add(string.Join(" ", broadTerms.Take(6)) + " in:name,description,readme");
        else if (cleaned.Length > 0) Add(cleaned + " in:name,description,readme");
        return list;
    }

    private static async Task<(List<AiSkillRepoCandidate>? Items, string Error, bool RateLimited)> SearchReposAsync(
        string query, int perPage, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var url = $"https://api.github.com/search/repositories?per_page={perPage}&q={Uri.EscapeDataString(query)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                var limited = res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
                              || body.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
                return (null, limited ? "搜索接口限流" : $"HTTP {(int)res.StatusCode}", limited);
            }
            return (ParseRepoSearchJson(body), "", false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return (null, "请求超时", false);
        }
        catch (Exception ex)
        {
            return (null, ex.Message, false);
        }
    }

    /// <summary>解析 GitHub 仓库搜索返回的 JSON（只取排序需要的字段；fork 直接跳过）。</summary>
    internal static List<AiSkillRepoCandidate> ParseRepoSearchJson(string? json)
    {
        var list = new List<AiSkillRepoCandidate>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return list;
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return list;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("fork", out var fork) && fork.ValueKind == JsonValueKind.True) continue;
                var full = GetString(item, "full_name");
                var slash = full.IndexOf('/');
                if (slash <= 0 || slash >= full.Length - 1) continue;

                var topics = new List<string>();
                if (item.TryGetProperty("topics", out var t) && t.ValueKind == JsonValueKind.Array)
                {
                    foreach (var topic in t.EnumerateArray())
                    {
                        var text = topic.GetString();
                        if (!string.IsNullOrWhiteSpace(text)) topics.Add(text.Trim().ToLowerInvariant());
                    }
                }

                var stars = item.TryGetProperty("stargazers_count", out var s) && s.TryGetInt32(out var n) ? n : 0;
                var pushedAt = DateTime.MinValue;
                var pushedText = GetString(item, "pushed_at");
                if (pushedText.Length == 0) pushedText = GetString(item, "updated_at");
                if (pushedText.Length > 0
                    && DateTimeOffset.TryParse(pushedText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                    pushedAt = dto.LocalDateTime;

                list.Add(new AiSkillRepoCandidate
                {
                    FullName = full,
                    Owner = full[..slash],
                    Name = full[(slash + 1)..],
                    Description = GetString(item, "description"),
                    Stars = stars,
                    PushedAt = pushedAt,
                    Topics = topics,
                    DefaultBranch = GetString(item, "default_branch"),
                    Archived = item.TryGetProperty("archived", out var archived) && archived.ValueKind == JsonValueKind.True,
                });
            }
        }
        catch
        {
            /* 返回格式不对时按没搜到处理 */
        }
        return list;
    }

    private static string BriefSearchText(string? text, int max)
    {
        var t = Regex.Replace((text ?? "").Trim(), @"\s+", " ");
        return t.Length > max ? t[..max] + "…" : t;
    }

    private static string GetString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return "";
        return (value.GetString() ?? "").Trim();
    }

    /// <summary>
    /// 给一个仓库打分：英文关键词在仓库名 / 简介 / 标签里命中越多越高，中文片段命中简介也加分，
    /// 名字里带 skill、简介提到技能、star 多、最近还在更新都有小额加权。0 分表示完全不沾边。
    /// </summary>
    internal static double ScoreRepo(AiSkillRepoCandidate repo, IReadOnlyList<string> enTerms, IReadOnlyList<string> zhChunks)
    {
        var name = repo.Name.ToLowerInvariant();
        var full = repo.FullName.ToLowerInvariant();
        var desc = (repo.Description ?? "").ToLowerInvariant();
        var topics = string.Join(" ", repo.Topics).ToLowerInvariant();
        var nameWords = Regex.Split(full, @"[^a-z0-9]+").Where(w => w.Length > 0).ToHashSet(StringComparer.Ordinal);

        double score = 0;
        var matchedTerms = 0;
        var hasAnyMatch = false;
        foreach (var term in enTerms.Select(t => t.ToLowerInvariant()).Distinct(StringComparer.Ordinal))
        {
            if (term.Length < 2) continue;
            var inName = nameWords.Contains(term)
                         || (term.Length >= 4 && (name.Contains(term, StringComparison.Ordinal) || full.Contains(term, StringComparison.Ordinal)));
            var inDesc = desc.Contains(term, StringComparison.Ordinal);
            var inTopics = topics.Contains(term, StringComparison.Ordinal);
            if (inName) score += 14;
            if (inDesc) score += 6;
            if (inTopics) score += 4;
            if (inName || inDesc || inTopics)
            {
                matchedTerms++;
                hasAnyMatch = true;
            }
        }
        var termCount = enTerms.Count(t => t.Trim().Length >= 2);
        if (termCount > 0 && matchedTerms > 0)
            score += 24.0 * matchedTerms / termCount;

        var zhMatched = false;
        foreach (var chunk in zhChunks.Distinct(StringComparer.Ordinal))
        {
            if (chunk.Length < 2) continue;
            if (desc.Contains(chunk, StringComparison.Ordinal) || name.Contains(chunk, StringComparison.Ordinal))
            {
                score += 12;
                zhMatched = true;
                continue;
            }
            var bigramHits = 0;
            for (var i = 0; i + 2 <= chunk.Length && bigramHits < 4; i++)
            {
                var gram = chunk.Substring(i, 2);
                if (desc.Contains(gram, StringComparison.Ordinal) || name.Contains(gram, StringComparison.Ordinal)) bigramHits++;
            }
            if (bigramHits > 0)
            {
                score += Math.Min(8, bigramHits * 2);
                zhMatched = true;
            }
        }
        if (enTerms.Count == 0 && zhChunks.Count > 0 && zhMatched) score += 16;

        if (!hasAnyMatch && !zhMatched) return 0;

        // 技能仓库信号
        if (name.Contains("skill", StringComparison.Ordinal) || desc.Contains("skill", StringComparison.Ordinal)
            || desc.Contains("技能", StringComparison.Ordinal) || topics.Contains("skill", StringComparison.Ordinal)
            || topics.Contains("agent-skills", StringComparison.Ordinal))
            score += 8;

        // 热度（封顶 10）与新鲜度
        score += Math.Min(10, Math.Log10(repo.Stars + 1) * 4);
        if (repo.PushedAt > DateTime.MinValue)
        {
            var age = DateTime.Now - repo.PushedAt;
            if (age.TotalDays <= 365) score += 4;
            else if (age.TotalDays <= 730) score += 2;
        }
        if (repo.Archived) score -= 15;
        return score;
    }

    // ───────────────────────── 确认仓库里有没有 SKILL.md ─────────────────────────

    private static async Task<(bool? HasSkill, IReadOnlyList<string> SkillPaths)> ProbeRepoSkillsAsync(
        AiSkillRepoCandidate repo, CancellationToken ct)
    {
        var branches = string.IsNullOrWhiteSpace(repo.DefaultBranch)
            ? new[] { "main", "master" }
            : new[] { repo.DefaultBranch };
        foreach (var branch in branches)
        {
            // 先问 jsDelivr 的文件清单（不受 GitHub API 60 次/小时限流），拿不到再问 GitHub trees 接口
            var paths = await ListRepoPathsViaJsDelivrAsync(repo.Owner, repo.Name, branch, ct).ConfigureAwait(false);
            if (paths is null)
            {
                var (blobs, _) = await FetchTreeAsync(repo.Owner, repo.Name, branch, ct).ConfigureAwait(false);
                paths = blobs?.Select(b => b.Path).ToList();
            }
            if (paths is null) continue;
            var dirs = ExtractSkillDirs(paths);
            return (dirs.Count > 0, dirs);
        }
        return (null, []);
    }

    private static async Task<IReadOnlyList<string>?> ListRepoPathsViaJsDelivrAsync(
        string owner, string repo, string branch, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            var url = $"https://data.jsdelivr.com/v1/packages/gh/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}@{Uri.EscapeDataString(branch)}?structure=flat";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.ParseAdd("application/json");
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            var json = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return ParseJsDelivrFileList(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            /* jsDelivr 清单拿不到（超时 / 仓库刚建还没缓存）时退回 GitHub trees 接口 */
            return null;
        }
    }

    /// <summary>解析 jsDelivr 包文件清单（files[].name，以 / 开头）成相对路径列表；格式不对返回 null。</summary>
    internal static IReadOnlyList<string>? ParseJsDelivrFileList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return null;
            var list = new List<string>();
            foreach (var file in files.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object) continue;
                if (!file.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String) continue;
                var name = (nameValue.GetString() ?? "").Replace('\\', '/').TrimStart('/');
                if (name.Length == 0) continue;
                list.Add(name);
                if (list.Count >= 20000) break;
            }
            return list;
        }
        catch
        {
            /* 清单解析失败按拿不到处理，调用方会退回 GitHub trees 接口 */
            return null;
        }
    }

    /// <summary>
    /// 从仓库文件路径里找出技能目录（SKILL.md 所在目录，根目录用空串表示）；
    /// 同名技能在多处镜像（如 packages/cli/skills/x 与 skills/x）时只留路径最短的那份，跳过依赖 / 隐藏目录。
    /// </summary>
    internal static IReadOnlyList<string> ExtractSkillDirs(IEnumerable<string> paths)
    {
        var dirs = new List<string>();
        var byLeaf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            var p = (raw ?? "").Replace('\\', '/').TrimStart('/');
            if (p.Length == 0) continue;
            var slash = p.LastIndexOf('/');
            var file = slash >= 0 ? p[(slash + 1)..] : p;
            if (!string.Equals(file, SkillFileName, StringComparison.OrdinalIgnoreCase)) continue;
            var dir = slash > 0 ? p[..slash] : "";
            if (dir.Length > 0 && dir.Split('/').Any(seg => seg.Length == 0 || seg.StartsWith('.')
                    || seg is "node_modules" or "vendor" or "dist" or "build" or "target"))
                continue;
            var leaf = dir.Length == 0 ? "." : dir[(dir.LastIndexOf('/') + 1)..];
            if (byLeaf.TryGetValue(leaf, out var existing))
            {
                if (existing.Length <= dir.Length) continue;
                dirs.Remove(existing);
            }
            byLeaf[leaf] = dir;
            dirs.Add(dir);
            if (dirs.Count >= 20) break;
        }
        return dirs;
    }
}