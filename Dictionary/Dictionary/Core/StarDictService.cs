using System.IO;

namespace DictionaryApp.Core
{
    /// <summary>
    /// Thread-safe, read-only dictionary query engine backed by Windows built-in winsqlite3.dll.
    /// Keeps temp_store in memory so zero temporary files are created outside &lt;exe_dir&gt;\data.
    /// </summary>
    public sealed class StarDictService : IDisposable
    {
        private const long FeaturedProbeWindow = 4500;
        private const int MaxSessionSeenFeatured = 2048;

        private const string ExactWordSql = """
            SELECT word, phonetic, definition, translation, exchange
            FROM stardict
            WHERE word = ?1
            LIMIT 1;
            """;

        private const string SwFallbackSql = """
            SELECT word, phonetic, definition, translation, exchange
            FROM stardict
            WHERE sw = ?1
            ORDER BY
                CASE WHEN word = ?2 COLLATE NOCASE THEN 0 ELSE 1 END,
                CASE WHEN oxford = 1 OR collins > 0 THEN 0 WHEN frq > 0 THEN 1 ELSE 2 END,
                CASE WHEN frq > 0 THEN frq ELSE 9999999 END ASC,
                length(word) ASC
            LIMIT 1;
            """;

        private const string ShortPrefixSql = """
            SELECT word, phonetic, translation, definition
            FROM stardict
            WHERE word >= ?1 AND word < ?2
            ORDER BY word COLLATE NOCASE ASC
            LIMIT ?3;
            """;

        private const string RankedPrefixSql = """
            SELECT word, phonetic, translation, definition
            FROM (
                SELECT word, sw, phonetic, translation, definition, oxford, collins, frq, bnc
                FROM stardict
                WHERE sw >= ?1 AND sw < ?2
                ORDER BY sw ASC
                LIMIT 600
            )
            ORDER BY
                CASE WHEN word = ?3 COLLATE NOCASE THEN 0
                     WHEN word LIKE '-%' OR word LIKE '%-' THEN 4
                     WHEN instr(word, '.') > 0 AND instr(?3, '.') = 0 THEN 3
                     WHEN instr(word, ' ') > 0 AND instr(?3, ' ') = 0 THEN 3
                     WHEN sw = ?1 AND length(?1) >= 3 THEN 1
                     ELSE 2 END,
                CASE WHEN oxford = 1 OR collins > 0 THEN 0
                     WHEN frq > 0 THEN 1
                     WHEN bnc > 0 THEN 2
                     ELSE 3 END,
                CASE WHEN frq > 0 THEN frq
                     WHEN bnc > 0 THEN bnc
                     ELSE 9999999 END ASC,
                length(word) ASC,
                word COLLATE NOCASE ASC
            LIMIT ?4;
            """;

        private const string CommonPhrasesSql = """
            SELECT word, translation, definition
            FROM (
                SELECT word, translation, definition, oxford, collins, frq, bnc
                FROM stardict
                WHERE word >= ?1 AND word < ?2
                LIMIT 2500
            )
            WHERE translation IS NOT NULL AND translation != ''
              AND word NOT LIKE '%(%'
              AND word NOT LIKE '%.%'
              AND word NOT LIKE '%-%'
            ORDER BY
                CASE WHEN oxford = 1 OR collins > 0 THEN 0
                     WHEN frq > 0 THEN 1
                     WHEN bnc > 0 THEN 2
                     ELSE 3 END,
                collins DESC,
                CASE WHEN frq > 0 THEN frq
                     WHEN bnc > 0 THEN bnc
                     ELSE 9999999 END ASC,
                length(word) ASC
            LIMIT ?3;
            """;

        private const string MaxRowIdSql = "SELECT MAX(rowid) FROM stardict;";

        private const string FeaturedWordsSql = """
            SELECT word, phonetic, translation
            FROM stardict
            WHERE rowid >= ?1 AND rowid < ?2
              AND (oxford = 1 OR collins >= 2)
              AND length(word) BETWEEN 4 AND 14
              AND phonetic IS NOT NULL AND phonetic != ''
              AND translation IS NOT NULL AND translation != ''
              AND word NOT LIKE '% %'
              AND word NOT LIKE '%-%'
              AND word NOT LIKE '%.%'
            LIMIT 20;
            """;

        private readonly Lock _sync = new();
        private readonly HashSet<string> _seenFeaturedWords = new(StringComparer.OrdinalIgnoreCase);
        private SqliteDbHandle? _db;
        private SqliteStmtHandle? _exactWordStmt;
        private SqliteStmtHandle? _swFallbackStmt;
        private SqliteStmtHandle? _shortPrefixStmt;
        private SqliteStmtHandle? _rankedPrefixStmt;
        private SqliteStmtHandle? _commonPhrasesStmt;
        private SqliteStmtHandle? _featuredWordsStmt;
        private long _maxRowId;
        private bool _disposed;

        public string DatabasePath { get; private set; } = AppPaths.DatabasePath;

        public bool IsLoaded
        {
            get
            {
                lock (_sync)
                {
                    return _db is { IsInvalid: false, IsClosed: false };
                }
            }
        }

        public string? LastError { get; private set; }

        public void Unload()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                CloseHandlesCore();
                LastError = null;
            }
        }

        public bool TryLoad(string? customPath = null)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                CloseHandlesCore();

                string targetPath = string.IsNullOrWhiteSpace(customPath) ? AppPaths.DatabasePath : customPath;
                DatabasePath = targetPath;

                if (!File.Exists(targetPath))
                {
                    LastError = "Database file not found.";
                    return false;
                }

                SqliteDbHandle? db = null;
                try
                {
                    int rc = WinSqlite3.OpenReadOnly(targetPath, out db);
                    if (rc != WinSqlite3.SQLITE_OK || db.IsInvalid)
                    {
                        LastError = $"Failed to open database (code {rc}).";
                        db.Dispose();
                        return false;
                    }

                    // Keep any sorting/subquery temporary structures strictly in RAM.
                    WinSqlite3.ExecuteNonQuery(db, "PRAGMA temp_store = MEMORY;");
                    WinSqlite3.ExecuteNonQuery(db, "PRAGMA cache_size = -8000;");

                    _exactWordStmt = WinSqlite3.Prepare(db, ExactWordSql);
                    _swFallbackStmt = WinSqlite3.Prepare(db, SwFallbackSql);
                    _shortPrefixStmt = WinSqlite3.Prepare(db, ShortPrefixSql);
                    _rankedPrefixStmt = WinSqlite3.Prepare(db, RankedPrefixSql);
                    _commonPhrasesStmt = TryPrepareOptional(db, CommonPhrasesSql);
                    _featuredWordsStmt = TryPrepareOptional(db, FeaturedWordsSql);
                    _maxRowId = QueryMaxRowId(db);
                    _seenFeaturedWords.Clear();
                    _db = db;
                    LastError = null;
                    return true;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    CloseHandlesCore();
                    db?.Dispose();
                    return false;
                }
            }
        }

        public LookupResult Query(string? rawInput, int maxSuggestions = 12, bool includePhrases = true)
        {
            string cleaned = StarDictParser.CleanQuery(rawInput);
            if (string.IsNullOrEmpty(cleaned))
            {
                return new LookupResult { Query = string.Empty };
            }

            lock (_sync)
            {
                if (_db is null || _db.IsInvalid || _exactWordStmt is null || _swFallbackStmt is null ||
                    _shortPrefixStmt is null || _rankedPrefixStmt is null)
                {
                    return new LookupResult { Query = cleaned };
                }

                string sw = StarDictParser.ToStrippedWord(cleaned);
                DictEntry? exact = LookupExactCore(cleaned, sw, includePhrases);
                List<DictSuggestion> suggestions = SearchSuggestionsCore(cleaned, sw, maxSuggestions);

                List<DictSuggestion> compoundParts = [];
                if (exact is null)
                {
                    List<string> tokens = StarDictParser.SplitCompoundTokens(cleaned);
                    foreach (string token in tokens)
                    {
                        DictEntry? partEntry = LookupExactCore(token, StarDictParser.ToStrippedWord(token), includePhrases: false);
                        if (partEntry is not null)
                        {
                            string summary = StarDictParser.BuildSingleLineSummary(
                                partEntry.RawTranslation,
                                partEntry.Definitions.Count > 0 ? partEntry.Definitions[0] : string.Empty);
                            compoundParts.Add(new DictSuggestion(partEntry.Word, partEntry.Phonetic, summary));
                        }
                    }
                }

                DictEntry? fallback = exact is null && compoundParts.Count == 0 && suggestions.Count > 0
                    ? LookupExactCore(suggestions[0].Word, StarDictParser.ToStrippedWord(suggestions[0].Word), includePhrases)
                    : null;

                return new LookupResult
                {
                    Query = cleaned,
                    ExactEntry = exact,
                    FallbackSuggestionEntry = fallback,
                    Suggestions = suggestions,
                    CompoundParts = compoundParts,
                };
            }
        }

        public DictEntry? LookupWord(string? word, bool includePhrases = true)
        {
            string cleaned = StarDictParser.CleanQuery(word);
            if (string.IsNullOrEmpty(cleaned))
            {
                return null;
            }

            lock (_sync)
            {
                if (_db is null || _db.IsInvalid)
                {
                    return null;
                }

                return LookupExactCore(cleaned, StarDictParser.ToStrippedWord(cleaned), includePhrases);
            }
        }

        public DictSuggestion? GetFeaturedWord(bool randomize, string? excludeWord = null)
        {
            lock (_sync)
            {
                if (_db is null || _db.IsInvalid || _featuredWordsStmt is null || _maxRowId <= 0)
                {
                    return null;
                }

                if (randomize && _seenFeaturedWords.Count >= MaxSessionSeenFeatured)
                {
                    _seenFeaturedWords.Clear();
                    if (!string.IsNullOrEmpty(excludeWord))
                    {
                        _seenFeaturedWords.Add(excludeWord);
                    }
                }

                ulong daySeed = Mix64((ulong)DateOnly.FromDateTime(DateTime.Today).DayNumber);

                for (int attempt = 0; attempt < 16; attempt++)
                {
                    long startRowId = randomize
                        ? Random.Shared.NextInt64(1, _maxRowId + 1)
                        : (long)(Mix64(daySeed + (ulong)attempt * 0x9E3779B97F4A7C15UL) % (ulong)_maxRowId) + 1L;

                    long endRowId = startRowId + FeaturedProbeWindow;
                    var candidates = new List<DictSuggestion>(20);

                    _featuredWordsStmt.Reset();
                    try
                    {
                        WinSqlite3.BindInt64(_featuredWordsStmt, 1, startRowId);
                        WinSqlite3.BindInt64(_featuredWordsStmt, 2, endRowId);

                        while (WinSqlite3.sqlite3_step(_featuredWordsStmt.DangerousGetHandle()) == WinSqlite3.SQLITE_ROW)
                        {
                            string w = WinSqlite3.GetColumnString(_featuredWordsStmt, 0);
                            if (!IsLatinHeadword(w))
                            {
                                continue;
                            }

                            if (!string.IsNullOrEmpty(excludeWord) &&
                                string.Equals(w, excludeWord, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            if (randomize && _seenFeaturedWords.Contains(w))
                            {
                                continue;
                            }

                            string ph = WinSqlite3.GetColumnString(_featuredWordsStmt, 1).Trim();
                            string tr = WinSqlite3.GetColumnString(_featuredWordsStmt, 2);
                            string summary = StarDictParser.BuildSingleLineSummary(tr);
                            if (!string.IsNullOrEmpty(summary))
                            {
                                candidates.Add(new DictSuggestion(w, ph, summary));
                            }
                        }
                    }
                    finally
                    {
                        _featuredWordsStmt.Reset();
                    }

                    if (candidates.Count > 0)
                    {
                        int pickIndex = randomize
                            ? Random.Shared.Next(candidates.Count)
                            : (int)(daySeed % (ulong)candidates.Count);
                        DictSuggestion chosen = candidates[pickIndex];
                        _seenFeaturedWords.Add(chosen.Word);
                        return chosen;
                    }
                }

                return null;
            }
        }

        private static long QueryMaxRowId(SqliteDbHandle db)
        {
            try
            {
                using SqliteStmtHandle stmt = WinSqlite3.Prepare(db, MaxRowIdSql);
                if (WinSqlite3.sqlite3_step(stmt.DangerousGetHandle()) == WinSqlite3.SQLITE_ROW)
                {
                    return WinSqlite3.GetColumnInt64(stmt, 0);
                }
            }
            catch
            {
            }

            return 0;
        }

        private static ulong Mix64(ulong z)
        {
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        private static bool IsLatinHeadword(string word)
        {
            foreach (char c in word)
            {
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')))
                {
                    return false;
                }
            }

            return word.Length >= 4;
        }

        private static SqliteStmtHandle? TryPrepareOptional(SqliteDbHandle db, string sql)
        {
            try
            {
                return WinSqlite3.Prepare(db, sql);
            }
            catch
            {
                return null;
            }
        }

        private DictEntry? LookupExactCore(string word, string sw, bool includePhrases)
        {
            if (_exactWordStmt is null || _swFallbackStmt is null)
            {
                return null;
            }

            string? matchedWord = null;
            string phonetic = string.Empty;
            string definition = string.Empty;
            string translation = string.Empty;
            string exchange = string.Empty;

            _exactWordStmt.Reset();
            try
            {
                WinSqlite3.BindText(_exactWordStmt, 1, word);
                if (WinSqlite3.sqlite3_step(_exactWordStmt.DangerousGetHandle()) == WinSqlite3.SQLITE_ROW)
                {
                    matchedWord = WinSqlite3.GetColumnString(_exactWordStmt, 0);
                    phonetic = WinSqlite3.GetColumnString(_exactWordStmt, 1);
                    definition = WinSqlite3.GetColumnString(_exactWordStmt, 2);
                    translation = WinSqlite3.GetColumnString(_exactWordStmt, 3);
                    exchange = WinSqlite3.GetColumnString(_exactWordStmt, 4);
                }
            }
            finally
            {
                _exactWordStmt.Reset();
            }

            if (matchedWord is null && !string.IsNullOrEmpty(sw))
            {
                _swFallbackStmt.Reset();
                try
                {
                    WinSqlite3.BindText(_swFallbackStmt, 1, sw);
                    WinSqlite3.BindText(_swFallbackStmt, 2, word);
                    if (WinSqlite3.sqlite3_step(_swFallbackStmt.DangerousGetHandle()) == WinSqlite3.SQLITE_ROW)
                    {
                        matchedWord = WinSqlite3.GetColumnString(_swFallbackStmt, 0);
                        phonetic = WinSqlite3.GetColumnString(_swFallbackStmt, 1);
                        definition = WinSqlite3.GetColumnString(_swFallbackStmt, 2);
                        translation = WinSqlite3.GetColumnString(_swFallbackStmt, 3);
                        exchange = WinSqlite3.GetColumnString(_swFallbackStmt, 4);
                    }
                }
                finally
                {
                    _swFallbackStmt.Reset();
                }
            }

            if (matchedWord is null)
            {
                return null;
            }

            IReadOnlyList<DictSuggestion> phrases = includePhrases
                ? LookupCommonPhrasesCore(matchedWord, maxPhrases: 6)
                : [];

            return StarDictParser.ParseEntry(matchedWord, phonetic, definition, translation, exchange, phrases);
        }

        private List<DictSuggestion> LookupCommonPhrasesCore(string headword, int maxPhrases)
        {
            var results = new List<DictSuggestion>(maxPhrases);
            if (_commonPhrasesStmt is null || headword.Length < 2 || headword.Length > 20 || !headword.All(char.IsLetter))
            {
                return results;
            }

            string prefix = headword.ToLowerInvariant() + " ";
            string upper = headword.ToLowerInvariant() + " ~";

            _commonPhrasesStmt.Reset();
            try
            {
                WinSqlite3.BindText(_commonPhrasesStmt, 1, prefix);
                WinSqlite3.BindText(_commonPhrasesStmt, 2, upper);
                WinSqlite3.BindInt(_commonPhrasesStmt, 3, maxPhrases);

                while (WinSqlite3.sqlite3_step(_commonPhrasesStmt.DangerousGetHandle()) == WinSqlite3.SQLITE_ROW)
                {
                    string w = WinSqlite3.GetColumnString(_commonPhrasesStmt, 0);
                    string tr = WinSqlite3.GetColumnString(_commonPhrasesStmt, 1);
                    string def = WinSqlite3.GetColumnString(_commonPhrasesStmt, 2);
                    string summary = StarDictParser.BuildSingleLineSummary(tr, def, stripLeadingPos: true);
                    if (!string.IsNullOrEmpty(summary))
                    {
                        results.Add(new DictSuggestion(w, string.Empty, summary));
                    }
                }
            }
            finally
            {
                _commonPhrasesStmt.Reset();
            }

            return results;
        }

        private List<DictSuggestion> SearchSuggestionsCore(string raw, string sw, int limit)
        {
            var results = new List<DictSuggestion>(limit);
            if (limit <= 0)
            {
                return results;
            }

            // Use fast alphabetical scan for 1-character inputs, and frequency-ranked sw range scan for >= 2 characters.
            if (sw.Length >= 2 && _rankedPrefixStmt is not null)
            {
                string upper = sw + "\uFFFF";
                _rankedPrefixStmt.Reset();
                try
                {
                    WinSqlite3.BindText(_rankedPrefixStmt, 1, sw);
                    WinSqlite3.BindText(_rankedPrefixStmt, 2, upper);
                    WinSqlite3.BindText(_rankedPrefixStmt, 3, raw);
                    WinSqlite3.BindInt(_rankedPrefixStmt, 4, limit);

                    while (WinSqlite3.sqlite3_step(_rankedPrefixStmt.DangerousGetHandle()) == WinSqlite3.SQLITE_ROW)
                    {
                        string w = WinSqlite3.GetColumnString(_rankedPrefixStmt, 0);
                        string ph = WinSqlite3.GetColumnString(_rankedPrefixStmt, 1);
                        string tr = WinSqlite3.GetColumnString(_rankedPrefixStmt, 2);
                        string def = WinSqlite3.GetColumnString(_rankedPrefixStmt, 3);
                        results.Add(StarDictParser.CreateHighlightedSuggestion(
                            w,
                            ph,
                            StarDictParser.BuildSingleLineSummary(tr, def),
                            raw));
                    }
                }
                finally
                {
                    _rankedPrefixStmt.Reset();
                }

                return results;
            }

            if (_shortPrefixStmt is not null)
            {
                string prefix = raw.ToLowerInvariant();
                string upper = prefix + "\uFFFF";
                _shortPrefixStmt.Reset();
                try
                {
                    WinSqlite3.BindText(_shortPrefixStmt, 1, prefix);
                    WinSqlite3.BindText(_shortPrefixStmt, 2, upper);
                    WinSqlite3.BindInt(_shortPrefixStmt, 3, limit);

                    while (WinSqlite3.sqlite3_step(_shortPrefixStmt.DangerousGetHandle()) == WinSqlite3.SQLITE_ROW)
                    {
                        string w = WinSqlite3.GetColumnString(_shortPrefixStmt, 0);
                        string ph = WinSqlite3.GetColumnString(_shortPrefixStmt, 1);
                        string tr = WinSqlite3.GetColumnString(_shortPrefixStmt, 2);
                        string def = WinSqlite3.GetColumnString(_shortPrefixStmt, 3);
                        results.Add(StarDictParser.CreateHighlightedSuggestion(
                            w,
                            ph,
                            StarDictParser.BuildSingleLineSummary(tr, def),
                            raw));
                    }
                }
                finally
                {
                    _shortPrefixStmt.Reset();
                }
            }

            return results;
        }

        private void CloseHandlesCore()
        {
            _exactWordStmt?.Dispose();
            _exactWordStmt = null;

            _swFallbackStmt?.Dispose();
            _swFallbackStmt = null;

            _shortPrefixStmt?.Dispose();
            _shortPrefixStmt = null;

            _rankedPrefixStmt?.Dispose();
            _rankedPrefixStmt = null;

            _commonPhrasesStmt?.Dispose();
            _commonPhrasesStmt = null;

            _featuredWordsStmt?.Dispose();
            _featuredWordsStmt = null;

            _maxRowId = 0;
            _seenFeaturedWords.Clear();

            _db?.Dispose();
            _db = null;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                CloseHandlesCore();
            }
        }
    }
}
