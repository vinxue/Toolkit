using System.Text;
using System.Text.RegularExpressions;

namespace DictionaryApp.Core
{
    public enum PosCategory
    {
        Neutral,
        Noun,
        Verb,
        Modifier,
        Function,
    }

    public sealed record TranslationLine(string Pos, string Meaning, PosCategory Category)
    {
        public bool HasPos => !string.IsNullOrEmpty(Pos);
    }

    public sealed record DefinitionLine(string IndexLabel, string Pos, string Text)
    {
        public bool HasPos => !string.IsNullOrEmpty(Pos);
    }

    public sealed record WordInflection(string Label, string Word);

    public sealed record DictSuggestion(
        string Word,
        string Phonetic,
        string Summary,
        string MatchedPrefix = "",
        string Remainder = "")
    {
        public bool HasPhonetic => !string.IsNullOrEmpty(Phonetic);
        public string DisplayRemainder => string.IsNullOrEmpty(MatchedPrefix) && string.IsNullOrEmpty(Remainder) ? Word : Remainder;
    }

    public sealed class DictEntry
    {
        public required string Word { get; init; }
        public required string Phonetic { get; init; }
        public required string RawTranslation { get; init; }
        public required IReadOnlyList<TranslationLine> Translations { get; init; }
        public required IReadOnlyList<string> Definitions { get; init; }
        public required IReadOnlyList<DefinitionLine> StructuredDefinitions { get; init; }
        public required IReadOnlyList<WordInflection> Inflections { get; init; }
        public IReadOnlyList<DictSuggestion> CommonPhrases { get; init; } = [];
        public string? LemmaWord { get; init; }

        public bool HasPhonetic => !string.IsNullOrEmpty(Phonetic);
        public bool HasTranslations => Translations.Count > 0;
        public bool HasDefinitions => Definitions.Count > 0;
        public bool HasInflections => Inflections.Count > 0;
        public bool HasCommonPhrases => CommonPhrases.Count > 0;
        public string FormattedPhonetic => string.IsNullOrEmpty(Phonetic) ? "Pronounce" : $"/{Phonetic}/";
    }

    public sealed class LookupResult
    {
        public required string Query { get; init; }
        public DictEntry? ExactEntry { get; init; }
        public DictEntry? FallbackSuggestionEntry { get; init; }
        public IReadOnlyList<DictSuggestion> Suggestions { get; init; } = [];
        public IReadOnlyList<DictSuggestion> CompoundParts { get; init; } = [];
    }

    public static partial class StarDictParser
    {
        private static readonly Dictionary<string, string> ExchangeLabels = new(StringComparer.OrdinalIgnoreCase)
        {
            ["0"] = "Lemma",
            ["p"] = "Past",
            ["d"] = "Participle",
            ["i"] = "Present",
            ["3"] = "3rd",
            ["r"] = "Comparative",
            ["t"] = "Superlative",
            ["s"] = "Plural",
        };

        // Matches leading POS markers like "n. ", "vt. ", "adj. ", "interj. ", or domain tags like "[医] ".
        [GeneratedRegex(@"^(?<pos>[a-zA-Z]{1,8}\.|\[[^\]]{1,8}\])\s*(?<rest>.+)$")]
        private static partial Regex PosLineRegex();

        [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|[_\-\s\./\\:]+")]
        private static partial Regex IdentifierSplitRegex();

        public static PosCategory ClassifyPos(string pos)
        {
            if (string.IsNullOrWhiteSpace(pos))
            {
                return PosCategory.Neutral;
            }

            string normalized = pos.Trim().TrimEnd('.').ToLowerInvariant();
            return normalized switch
            {
                "n" or "noun" or "pron" or "num" or "na" => PosCategory.Noun,
                "v" or "vt" or "vi" or "aux" or "verb" => PosCategory.Verb,
                "a" or "adj" or "adv" or "s" => PosCategory.Modifier,
                "prep" or "conj" or "int" or "interj" or "art" or "det" => PosCategory.Function,
                _ => PosCategory.Neutral,
            };
        }

        public static DictSuggestion CreateHighlightedSuggestion(string word, string phonetic, string summary, string rawQuery)
        {
            if (string.IsNullOrEmpty(word) || string.IsNullOrWhiteSpace(rawQuery))
            {
                return new DictSuggestion(word, phonetic, summary, string.Empty, word);
            }

            string trimmedQuery = rawQuery.Trim();
            if (word.StartsWith(trimmedQuery, StringComparison.OrdinalIgnoreCase))
            {
                int len = Math.Min(trimmedQuery.Length, word.Length);
                return new DictSuggestion(word, phonetic, summary, word[..len], word[len..]);
            }

            // Match stripped alphanumeric prefix across hyphens/dots (e.g. query "lookup" -> "**look-up**").
            string querySw = ToStrippedWord(trimmedQuery);
            if (!string.IsNullOrEmpty(querySw))
            {
                int swIdx = 0;
                int wordIdx = 0;
                while (wordIdx < word.Length && swIdx < querySw.Length)
                {
                    char wc = char.ToLowerInvariant(word[wordIdx]);
                    if ((wc >= 'a' && wc <= 'z') || (wc >= '0' && wc <= '9'))
                    {
                        if (wc != querySw[swIdx])
                        {
                            break;
                        }

                        swIdx++;
                        wordIdx++;
                    }
                    else if (swIdx > 0)
                    {
                        wordIdx++;
                    }
                    else
                    {
                        break;
                    }
                }

                if (swIdx == querySw.Length && wordIdx <= word.Length)
                {
                    return new DictSuggestion(word, phonetic, summary, word[..wordIdx], word[wordIdx..]);
                }
            }

            return new DictSuggestion(word, phonetic, summary, string.Empty, word);
        }

        public static string CleanQuery(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            ReadOnlySpan<char> span = raw.AsSpan().Trim();
            // Strip surrounding quotes/brackets copied from code or articles, while keeping internal apostrophes/dots.
            while (span.Length > 0 && span[0] is '"' or '\'' or '“' or '”' or '‘' or '’' or '(' or ')' or '[' or ']' or '{' or '}' or '<' or '>' or ',' or ';' or ':' or '!' or '?')
            {
                span = span[1..].TrimStart();
            }

            while (span.Length > 1 && span[^1] is '"' or '\'' or '“' or '”' or '‘' or '’' or '(' or ')' or '[' or ']' or '{' or '}' or '<' or '>' or ',' or ';' or ':' or '!' or '?')
            {
                span = span[..^1].TrimEnd();
            }

            if (span.Length > 96)
            {
                span = span[..96];
            }

            // Collapse internal newlines/tabs into single spaces.
            var sb = new StringBuilder(span.Length);
            bool prevSpace = false;
            foreach (char c in span)
            {
                if (char.IsWhiteSpace(c))
                {
                    if (!prevSpace)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                }
                else if (!char.IsControl(c))
                {
                    sb.Append(c);
                    prevSpace = false;
                }
            }

            return sb.ToString().Trim();
        }

        /// <summary>
        /// Computes ECDICT's 'sw' stripped-word index key: lowercase ASCII alphanumeric characters only.
        /// </summary>
        public static string ToStrippedWord(ReadOnlySpan<char> input)
        {
            var sb = new StringBuilder(input.Length);
            foreach (char c in input)
            {
                if (c is >= 'a' and <= 'z' || c is >= '0' and <= '9')
                {
                    sb.Append(c);
                }
                else if (c is >= 'A' and <= 'Z')
                {
                    sb.Append((char)(c + 32));
                }
            }

            return sb.ToString();
        }

        public static List<string> SplitCompoundTokens(string query)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(query))
            {
                return result;
            }

            string[] parts = IdentifierSplitRegex().Split(query);
            if (parts.Length <= 1)
            {
                return result;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in parts)
            {
                string token = part.Trim();
                if (token.Length >= 2 && token.All(char.IsLetter) && seen.Add(token))
                {
                    result.Add(token.ToLowerInvariant());
                    if (result.Count >= 8)
                    {
                        break;
                    }
                }
            }

            return result.Count >= 2 ? result : [];
        }

        public static DictEntry ParseEntry(
            string word,
            string phonetic,
            string definition,
            string translation,
            string exchange,
            IReadOnlyList<DictSuggestion>? commonPhrases = null)
        {
            string normalizedTrans = NormalizeMultiline(translation);
            string normalizedDef = NormalizeMultiline(definition);

            var translations = new List<TranslationLine>();
            foreach (string rawLine in normalizedTrans.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                Match m = PosLineRegex().Match(rawLine);
                if (m.Success)
                {
                    string pos = m.Groups["pos"].Value;
                    translations.Add(new TranslationLine(pos, m.Groups["rest"].Value, ClassifyPos(pos)));
                }
                else
                {
                    translations.Add(new TranslationLine(string.Empty, rawLine, PosCategory.Neutral));
                }
            }

            var definitions = normalizedDef
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            var structuredDefs = new List<DefinitionLine>(definitions.Count);
            for (int i = 0; i < definitions.Count; i++)
            {
                string rawDef = definitions[i];
                Match m = PosLineRegex().Match(rawDef);
                if (m.Success)
                {
                    structuredDefs.Add(new DefinitionLine($"{i + 1}.", m.Groups["pos"].Value, m.Groups["rest"].Value));
                }
                else
                {
                    structuredDefs.Add(new DefinitionLine($"{i + 1}.", string.Empty, rawDef));
                }
            }

            var inflections = new List<WordInflection>();
            string? lemma = null;
            if (!string.IsNullOrWhiteSpace(exchange))
            {
                foreach (string item in exchange.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int colon = item.IndexOf(':');
                    if (colon <= 0 || colon >= item.Length - 1)
                    {
                        continue;
                    }

                    string key = item[..colon];
                    string val = item[(colon + 1)..].Trim();
                    if (string.IsNullOrEmpty(val))
                    {
                        continue;
                    }

                    if (key == "0" && !string.Equals(val, word, StringComparison.OrdinalIgnoreCase))
                    {
                        lemma = val;
                    }

                    if (ExchangeLabels.TryGetValue(key, out string? label))
                    {
                        inflections.Add(new WordInflection(label, val));
                    }
                }
            }

            return new DictEntry
            {
                Word = word,
                Phonetic = phonetic.Trim(),
                RawTranslation = normalizedTrans,
                Translations = translations,
                Definitions = definitions,
                StructuredDefinitions = structuredDefs,
                Inflections = inflections,
                CommonPhrases = commonPhrases ?? [],
                LemmaWord = lemma,
            };
        }

        public static string BuildSingleLineSummary(string translation, string definition = "", bool stripLeadingPos = false)
        {
            string source = !string.IsNullOrWhiteSpace(translation) ? translation : definition;
            if (string.IsNullOrWhiteSpace(source))
            {
                return string.Empty;
            }

            string normalized = NormalizeMultiline(source);
            if (stripLeadingPos)
            {
                string[] lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (int i = 0; i < lines.Length; i++)
                {
                    Match m = PosLineRegex().Match(lines[i]);
                    if (m.Success)
                    {
                        lines[i] = m.Groups["rest"].Value;
                    }
                }

                normalized = string.Join(" · ", lines);
            }
            else
            {
                normalized = normalized.Replace('\n', ';').Replace(";;", ";").Replace(";", " · ").Trim();
            }

            return normalized.Length > 64 ? string.Concat(normalized.AsSpan(0, 64), "…") : normalized;
        }

        private static string NormalizeMultiline(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return text
                .Replace("\\r\\n", "\n", StringComparison.Ordinal)
                .Replace("\\n", "\n", StringComparison.Ordinal)
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Trim();
        }
    }
}
