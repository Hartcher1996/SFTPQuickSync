using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SFTPQuickSync.Services;

/// <summary>
/// 自定义忽略规则匹配器（类似 .gitignore 简化版）。
/// 规则语法：
///   - 每行一条规则，支持 glob 通配符 * / ?
///   - ** 匹配任意层级目录
///   - 以 / 结尾表示只匹配目录（如 node_modules/）
///   - 以 / 开头表示从根目录开始匹配（如 /build/）
///   - 不含 / 的规则匹配任意层级的同名文件/目录（如 *.log）
///   - 以 # 开头为注释
/// 空行或注释行会被跳过。
/// </summary>
public class IgnoreMatcher
{
    private readonly List<IgnoreRule> _rules = new();

    /// <summary>从多行文本构建匹配器</summary>
    public IgnoreMatcher(string? patterns)
    {
        if (string.IsNullOrWhiteSpace(patterns)) return;

        foreach (var rawLine in patterns.Split('\n'))
        {
            var line = rawLine.Trim('\r', ' ');
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("#")) continue;

            _rules.Add(new IgnoreRule(line));
        }
    }

    /// <summary>是否需要忽略指定的相对路径</summary>
    /// <param name="relativePath">相对根目录的路径（用 / 分隔）</param>
    /// <param name="isDirectory">是否为目录</param>
    public bool IsIgnored(string relativePath, bool isDirectory)
    {
        if (_rules.Count == 0) return false;

        relativePath = relativePath.Replace('\\', '/').TrimStart('/');

        foreach (var rule in _rules)
        {
            if (rule.Matches(relativePath, isDirectory))
                return true;
        }
        return false;
    }

    /// <summary>规则条数</summary>
    public int Count => _rules.Count;

    /// <summary>单条忽略规则</summary>
    private class IgnoreRule
    {
        private readonly Regex _regex;
        private readonly bool _dirOnly;
        private readonly string _original;

        public IgnoreRule(string pattern)
        {
            _original = pattern;
            _dirOnly = pattern.EndsWith("/");
            _regex = new Regex(BuildRegex(pattern), RegexOptions.IgnoreCase);
        }

        public bool Matches(string relativePath, bool isDirectory)
        {
            if (_dirOnly && !isDirectory) return false;
            return _regex.IsMatch(relativePath);
        }

        /// <summary>将 glob 规则转换为正则（实例方法，可访问 _dirOnly）</summary>
        private string BuildRegex(string pattern)
        {
            // 去掉结尾的 /
            pattern = pattern.TrimEnd('/');
            var anchored = pattern.StartsWith("/");
            if (anchored) pattern = pattern.TrimStart('/');

            var sb = new StringBuilder();
            sb.Append(anchored ? "^" : "(^|/)");
            sb.Append("(");

            int i = 0;
            while (i < pattern.Length)
            {
                char c = pattern[i];
                switch (c)
                {
                    case '*':
                        if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                        {
                            // ** 匹配任意层级（含 /）
                            sb.Append(".*");
                            i += 2;
                            // 处理 **/ 中的 /
                            if (i < pattern.Length && pattern[i] == '/')
                            {
                                sb.Append("/?");
                                i++;
                            }
                        }
                        else
                        {
                            // * 匹配除 / 外任意字符
                            sb.Append("[^/]*");
                            i++;
                        }
                        break;
                    case '?':
                        sb.Append("[^/]");
                        i++;
                        break;
                    case '.':
                    case '+':
                    case '(':
                    case ')':
                    case '^':
                    case '$':
                    case '{':
                    case '}':
                    case '|':
                    case '\\':
                        sb.Append('\\').Append(c);
                        i++;
                        break;
                    default:
                        sb.Append(c);
                        i++;
                        break;
                }
            }

            sb.Append(")");
            // 目录规则：匹配该路径下的所有内容
            sb.Append(_dirOnly ? "(/.*)?$" : "$");
            return sb.ToString();
        }

        public override string ToString() => _original;
    }
}
