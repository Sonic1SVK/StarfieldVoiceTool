using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Core;
using Lucene.Net.Analysis.Miscellaneous;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.QueryParsers.Classic;
using Lucene.Net.Search;
using Lucene.Net.Store;
using Lucene.Net.Util;
using System.Text.RegularExpressions;
using Serilog;
using StarfieldVT.Core.Filesystem;
using StarfieldVT.Core.Models;
using Path = System.IO.Path;

namespace StarfieldVT.Core;

public class LuceneManager : IDisposable
{
    const LuceneVersion AppLuceneVersion = LuceneVersion.LUCENE_48;
    private static readonly string BasePath = AppDataFolder.GetAppDataFolder();
    private static readonly string IndexPath = Path.Join(BasePath, "index");
    private static readonly Dictionary<string, Analyzer> PerFieldAnalyzers = new()
    {
        { "master", new KeywordAnalyzer() }
    };
    // The index holds every word. A search leaves out common English words ("the", "no"), unless it has no others.
    private static readonly Analyzer EveryWord = new PerFieldAnalyzerWrapper(
        new StandardAnalyzer(AppLuceneVersion, Lucene.Net.Analysis.Util.CharArraySet.Empty), PerFieldAnalyzers);
    private static readonly Analyzer NoCommonWords = new PerFieldAnalyzerWrapper(new StandardAnalyzer(AppLuceneVersion), PerFieldAnalyzers);
    // Punctuation in dialogue: a "?" that ends a word ("What?"), and a ":" that isn't after a field name ("Warning: combat").
    private static readonly Regex Punctuation = new(@"\?+(?![\w?])|(?<!\b(?:dialogue|master|wemPath|voiceType)):", RegexOptions.CultureInvariant);
    // A search with any of these besides that punctuation uses Lucene's patterns, such as "sh?p" or "*:*".
    private static readonly char[] PatternSyntax = @"*?/\[]{}^~".ToCharArray();
    private readonly IndexWriterConfig _indexConfig;
    private readonly FSDirectory _dir;
    private readonly IndexWriter _writer;
    private static readonly Lazy<LuceneManager> LazyInstance = new(() => new LuceneManager(IndexPath));

    public static LuceneManager Instance() => LazyInstance.Value;

    /// <summary>Open or create the index in this folder. The tool uses <see cref="Instance"/>; tests use their own folder.</summary>
    public LuceneManager(string indexPath)
    {
        try
        {
            _indexConfig = new IndexWriterConfig(AppLuceneVersion, EveryWord)
            {
                OpenMode = OpenMode.CREATE_OR_APPEND
            };
            _dir = FSDirectory.Open(indexPath);
            _writer = new IndexWriter(_dir, _indexConfig);
            _writer.Commit();
        }
        catch (Exception e)
        {
            Log.Error(e, "Failed to create a Lucene Manager {0}", e);
            throw;
        }
    }

    /// <summary>How many voice lines the index holds (0 when it was never built or was deleted).</summary>
    public int DocumentCount => _writer.NumDocs;

    public void DeleteIndex()
    {
        _writer.DeleteAll();
        _writer.Commit();
    }

    public void AddDocumentWithoutCommitting(VoiceLine voiceLine)
    {
        Log.Debug(
            "Adding document with voice type {0} dialogue {1} to lucene index at {2}",
            voiceLine.VoiceType,
            voiceLine.Dialogue,
            IndexPath);
        var doc = new Document
        {
            new StringField("master", voiceLine.ModName, Field.Store.YES),
            new StringField("wemPath", voiceLine.Filename, Field.Store.YES),
            new TextField("dialogue", voiceLine.Dialogue, Field.Store.YES),
            new StringField("voiceType", voiceLine.VoiceType, Field.Store.YES)
        };

        _writer.AddDocument(doc);
    }

    public void CommitWrites()
    {
        _writer.Flush(triggerMerge: false, applyAllDeletes: false);
        _writer.Commit();
    }

    /// <summary>
    /// Parse what the user typed into the filter box. Lucene syntax (phrases, wildcards, AND/OR) works
    /// when it is well formed; anything else, like a lone quote or bracket, is searched literally. A
    /// question mark after a word and a colon are punctuation, unless the search also uses patterns.
    /// </summary>
    public static Query ParseUserQuery(QueryParser parser, string searchText)
    {
        try
        {
            return parser.Parse(EscapePunctuation(searchText));
        }
        catch (ParseException)
        {
            // lowercase too, so a bare AND/OR/NOT is a word rather than an operator; the analyzer lowercases anyway
            return parser.Parse(QueryParserBase.Escape(searchText.ToLowerInvariant()));
        }
    }

    private static string EscapePunctuation(string searchText) =>
        Punctuation.Replace(searchText, "").IndexOfAny(PatternSyntax) >= 0
            ? searchText
            : Punctuation.Replace(searchText, match => QueryParserBase.Escape(match.Value));

    /// <summary>The query for a search text. When it has only common words, such as "No", they are searched.</summary>
    private static Query BuildTextQuery(string searchText)
    {
        var query = ParseUserQuery(new QueryParser(AppLuceneVersion, "dialogue", NoCommonWords), searchText);
        return query is BooleanQuery { Clauses.Count: 0 }
            ? ParseUserQuery(new QueryParser(AppLuceneVersion, "dialogue", EveryWord), searchText)
            : query;
    }

    /// <summary>Lines of this voice type. Plugins spell the same voice type with different capital letters.</summary>
    private static Query VoiceTypeQuery(IndexReader reader, string voiceType)
    {
        var query = new BooleanQuery { { new TermQuery(new Term("voiceType", voiceType)), Occur.SHOULD } };
        var spellings = MultiFields.GetTerms(reader, "voiceType")?.GetEnumerator();
        while (spellings != null && spellings.MoveNext())
        {
            var spelling = spellings.Term.Utf8ToString();
            if (spelling != voiceType && spelling.Equals(voiceType, StringComparison.OrdinalIgnoreCase))
            {
                query.Add(new TermQuery(new Term("voiceType", spelling)), Occur.SHOULD);
            }
        }

        return query;
    }

    /// <param name="master">Restrict to this plugin, or search every plugin when null.</param>
    /// <param name="voiceType">Restrict to this voice type in any capital letters, or search every voice type when null.</param>
    public IReadOnlyList<VoiceLine> FreeTextSearch(string searchText, string? master, string? voiceType)
    {
        using var reader = DirectoryReader.Open(_dir);
        var boolQuery = new BooleanQuery
        {
            { BuildTextQuery(searchText), Occur.MUST }
        };

        if (master != null)
        {
            boolQuery.Add(new TermQuery(new Term("master", master)), Occur.MUST);
        }

        if (voiceType != null)
        {
            boolQuery.Add(VoiceTypeQuery(reader, voiceType), Occur.MUST);
        }

        Log.Debug("Searching with query: {Query}", boolQuery.ToString());

        var searcher = new IndexSearcher(reader);
        var docs = searcher.Search(boolQuery, Math.Max(1, reader.MaxDoc));

        // enumerate them now, otherwise the reader will have been disposed
        return docs.ScoreDocs.Select(doc =>
        {
            var fullDoc = searcher.Doc(doc.Doc);
            return new VoiceLine(
                fullDoc.Get("wemPath"),
                fullDoc.Get("dialogue"),
                fullDoc.Get("master"),
                fullDoc.Get("voiceType")
            );
        }).ToList();
    }

    public void Dispose()
    {
        _writer.Dispose();
        _dir.Dispose();
    }
}
