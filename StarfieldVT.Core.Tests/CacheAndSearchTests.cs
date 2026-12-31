using Lucene.Net.Analysis.Standard;
using Lucene.Net.QueryParsers.Classic;
using Lucene.Net.Util;

using StarfieldVT.Core;
using StarfieldVT.Core.Models;

namespace StarfieldVT.Core.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("svt-tests-").FullName;
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

public class GameFingerprintTests
{
    [Fact]
    public void Fingerprint_IsStableAndTracksPluginsArchivesAndLoadOrder()
    {
        using var dir = new TempDir();
        var data = Path.Combine(dir.Path, "Data");
        Directory.CreateDirectory(data);
        var pluginsTxt = Path.Combine(dir.Path, "Plugins.txt");
        File.WriteAllText(Path.Combine(data, "Starfield.esm"), "a");
        File.WriteAllText(Path.Combine(data, "readme.txt"), "ignored");
        File.WriteAllText(pluginsTxt, "*Mod.esp");

        var original = GameFingerprint.Compute(data, pluginsTxt);
        Assert.Equal(original, GameFingerprint.Compute(data, pluginsTxt));

        File.WriteAllText(Path.Combine(data, "readme.txt"), "still ignored");
        Assert.Equal(original, GameFingerprint.Compute(data, pluginsTxt));

        File.WriteAllText(Path.Combine(data, "Mod - Voices_en.ba2"), "new archive");
        var withArchive = GameFingerprint.Compute(data, pluginsTxt);
        Assert.NotEqual(original, withArchive);

        File.WriteAllText(pluginsTxt, "*Other.esp");
        Assert.NotEqual(withArchive, GameFingerprint.Compute(data, pluginsTxt));
    }

    [Fact]
    public void Fingerprint_TracksLooseStringFiles()
    {
        using var dir = new TempDir();
        var pluginsTxt = Path.Combine(dir.Path, "Plugins.txt");
        var strings = Directory.CreateDirectory(Path.Combine(dir.Path, "Strings")).FullName;
        var original = GameFingerprint.Compute(dir.Path, pluginsTxt);

        File.WriteAllText(Path.Combine(strings, "readme.txt"), "ignored");
        Assert.Equal(original, GameFingerprint.Compute(dir.Path, pluginsTxt));

        var translation = Path.Combine(strings, "Mod_en.ILSTRINGS");
        File.WriteAllText(translation, "text");
        var added = GameFingerprint.Compute(dir.Path, pluginsTxt);
        Assert.NotEqual(original, added);

        File.WriteAllText(translation, "other text");
        var changed = GameFingerprint.Compute(dir.Path, pluginsTxt);
        Assert.NotEqual(added, changed);

        File.Move(translation, Path.Combine(strings, "mod_en.ILSTRINGS"));
        Assert.NotEqual(changed, GameFingerprint.Compute(dir.Path, pluginsTxt));
    }
}

public class CancelledRebuildTests
{
    [Fact]
    public void BeginRebuild_DeletesTheCacheBeforeEmptyingTheIndex()
    {
        using var dir = new TempDir();
        var cache = new VoiceLineTreeCacheManager(Path.Combine(dir.Path, "cache.json"));
        cache.SaveCurrentTree([new Master("Starfield.esm", [])], "F1");
        Assert.NotNull(cache.TryToLoadCache("F1"));

        var cacheGoneWhenIndexEmptied = false;
        cache.BeginRebuild(() => cacheGoneWhenIndexEmptied = cache.TryToLoadCache("F1") == null);

        Assert.True(cacheGoneWhenIndexEmptied);
        // the rebuild was cancelled before it saved a new cache: the next start must rebuild, not trust F1
        Assert.Null(cache.TryToLoadCache("F1"));
    }

    [Fact]
    public void BeginRebuild_LeavesNoCacheWhenEmptyingTheIndexFails()
    {
        using var dir = new TempDir();
        var cache = new VoiceLineTreeCacheManager(Path.Combine(dir.Path, "cache.json"));
        cache.SaveCurrentTree([new Master("Starfield.esm", [])], "F1");

        Assert.Throws<IOException>(() => cache.BeginRebuild(() => throw new IOException("locked")));

        Assert.Null(cache.TryToLoadCache("F1"));
    }

    [Fact]
    public void IsIndexLocked_FindsTheLuceneLockErrorInsideAnotherException()
    {
        var locked = new Lucene.Net.Store.LockObtainFailedException("Lock obtain timed out");
        Assert.True(StarfieldVT.Core.Export.VoiceIndexPlan.IsIndexLocked(new TypeInitializationException("X", locked)));
        Assert.False(StarfieldVT.Core.Export.VoiceIndexPlan.IsIndexLocked(new IOException("other")));
        Assert.False(string.IsNullOrWhiteSpace(StarfieldVT.Core.Export.VoiceIndexPlan.IndexLockedWindowMessage));
    }
}

public class LooseVoiceFileTests
{
    [Fact]
    public void GetLooseVoiceFiles_FindsWemUnderSoundVoiceInAnyCase()
    {
        using var dir = new TempDir();
        var voiceType = Path.Combine(dir.Path, "sound", "VOICE", "MyMod.esp", "npcfx");
        Directory.CreateDirectory(voiceType);
        File.WriteAllBytes(Path.Combine(voiceType, "00000001.wem"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(voiceType, "00000001.ffxanim"), "lip sync, not audio");

        var files = VoiceArchiveManager.GetLooseVoiceFiles(dir.Path);

        var file = Assert.Single(files);
        Assert.Equal("sound/VOICE/MyMod.esp/npcfx/00000001.wem", file.Path);
        Assert.Equal("MyMod.esp", VoicePaths.GetPluginFolder(file.Path));
        Assert.Equal([1, 2, 3], file.GetBytes());
        Assert.Equal(3u, file.Size);
    }

    [Fact]
    public void Shared_ReusesTheInstanceWhenThePathHasATrailingSeparator()
    {
        using var dir = new TempDir();
        VoiceArchiveManager.ResetShared();
        var withSeparator = VoiceArchiveManager.Shared(dir.Path + Path.DirectorySeparatorChar);
        Assert.Same(withSeparator, VoiceArchiveManager.Shared(dir.Path + Path.DirectorySeparatorChar));
        Assert.Same(withSeparator, VoiceArchiveManager.Shared(dir.Path));
        VoiceArchiveManager.ResetShared();
    }

    [Fact]
    public void FindFile_MatchesLoosePathsWithEitherSlashAndAnyCase()
    {
        using var dir = new TempDir();
        var voiceType = Path.Combine(dir.Path, "Sound", "Voice", "MyMod.esp", "npcfx");
        Directory.CreateDirectory(voiceType);
        File.WriteAllBytes(Path.Combine(voiceType, "00000001.wem"), [1]);

        var manager = new VoiceArchiveManager(dir.Path, includeAllModVoices: true);

        Assert.NotNull(manager.FindFile("sound/voice/mymod.esp/npcfx/00000001.wem"));
        Assert.NotNull(manager.FindFile(@"Sound\Voice\MyMod.esp\npcfx\00000001.wem"));
        Assert.Null(manager.FindFile("sound/voice/mymod.esp/npcfx/00000002.wem"));
    }

    [Fact]
    public void GetLooseVoiceFiles_IsEmptyWithoutVoiceFolder()
    {
        using var dir = new TempDir();
        Assert.Empty(VoiceArchiveManager.GetLooseVoiceFiles(dir.Path));
    }

    [Fact]
    public void BuildWemMap_StopsWhenAnotherProgramHoldsAnArchive()
    {
        // skipping it would save a cache without its lines
        using var dir = new TempDir();
        var archive = Path.Combine(dir.Path, "Mod - Voices_en.ba2");
        File.WriteAllText(archive, "not an archive");

        using var held = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Throws<IOException>(() => new VoiceArchiveManager(dir.Path).BuildWemMap());
    }

    [Fact]
    public void BuildWemMap_SkipsDamagedVoiceArchive()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "Mod - Voices_en.ba2"), "not an archive");

        var manager = new VoiceArchiveManager(dir.Path);
        var map = manager.BuildWemMap();

        Assert.Empty(map);
    }

    [Fact]
    public void Fingerprint_TracksOptionAndLooseVoiceFilesOnlyWhenEnabled()
    {
        using var dir = new TempDir();
        var data = Path.Combine(dir.Path, "Data");
        var voiceType = Path.Combine(data, "Sound", "Voice", "MyMod.esp", "npcfx");
        Directory.CreateDirectory(voiceType);
        var pluginsTxt = Path.Combine(dir.Path, "Plugins.txt");

        var off = GameFingerprint.Compute(data, pluginsTxt);
        var on = GameFingerprint.Compute(data, pluginsTxt, includeAllModVoices: true);
        Assert.NotEqual(off, on);

        File.WriteAllBytes(Path.Combine(voiceType, "00000001.wem"), [1]);
        Assert.Equal(off, GameFingerprint.Compute(data, pluginsTxt));
        Assert.NotEqual(on, GameFingerprint.Compute(data, pluginsTxt, includeAllModVoices: true));
    }
}

public class CacheManagerTests
{
    private static List<Master> SampleTree() =>
    [
        new Master("Starfield.esm",
        [
            new VoiceType
            {
                FromMaster = "Starfield.esm",
                EditorId = "npcmboe",
                VoiceLines = [new VoiceLine("sound/voice/starfield.esm/npcmboe/00000001.wem", "Hello", "Starfield.esm", "npcmboe")]
            }
        ])
    ];

    [Fact]
    public void Cache_RoundTripsWhenFingerprintMatches()
    {
        using var dir = new TempDir();
        var manager = new VoiceLineTreeCacheManager(Path.Combine(dir.Path, "cache.json"));
        manager.SaveCurrentTree(SampleTree(), "fp1");

        var loaded = manager.TryToLoadCache("fp1");

        Assert.NotNull(loaded);
        var line = Assert.Single(Assert.Single(Assert.Single(loaded).VoiceTypes).VoiceLines);
        Assert.Equal("Hello", line.Dialogue);
    }

    [Fact]
    public void Cache_IsStaleWhenFingerprintDiffers()
    {
        using var dir = new TempDir();
        var manager = new VoiceLineTreeCacheManager(Path.Combine(dir.Path, "cache.json"));
        manager.SaveCurrentTree(SampleTree(), "fp1");

        Assert.Null(manager.TryToLoadCache("fp2"));
    }

    [Fact]
    public void Cache_IsStaleWhenWrittenByAnotherVersion()
    {
        using var dir = new TempDir();
        var cachePath = Path.Combine(dir.Path, "cache.json");
        File.WriteAllText(cachePath, """{"Masters":[],"Version":"0.5.0.0","GameFingerprint":"fp1"}""");

        Assert.Null(new VoiceLineTreeCacheManager(cachePath).TryToLoadCache("fp1"));
    }

    [Fact]
    public void Cache_IgnoresCorruptFile()
    {
        using var dir = new TempDir();
        var cachePath = Path.Combine(dir.Path, "cache.json");
        File.WriteAllText(cachePath, "{ not json");

        Assert.Null(new VoiceLineTreeCacheManager(cachePath).TryToLoadCache("fp1"));
    }
}

public class SearchQueryTests
{
    private static QueryParser Parser() =>
        new(LuceneVersion.LUCENE_48, "dialogue", new StandardAnalyzer(LuceneVersion.LUCENE_48));

    [Theory]
    [InlineData("\"")]
    [InlineData("(")]
    [InlineData("?")]
    [InlineData("*ship")]
    [InlineData("where are you [")]
    [InlineData("AND")]
    public void ParseUserQuery_DoesNotThrowOnIncompleteSyntax(string input)
    {
        Assert.NotNull(LuceneManager.ParseUserQuery(Parser(), input));
    }

    [Fact]
    public void ParseUserQuery_KeepsValidLuceneSyntax()
    {
        // a phrase stays a phrase ("on" is a stop word, so it becomes a gap)
        var phrase = LuceneManager.ParseUserQuery(Parser(), "\"captain on deck\"");
        Assert.IsType<Lucene.Net.Search.PhraseQuery>(phrase);
        Assert.Equal("dialogue:\"captain ? deck\"", phrase.ToString());

        var wildcard = LuceneManager.ParseUserQuery(Parser(), "capt*");
        Assert.IsType<Lucene.Net.Search.PrefixQuery>(wildcard);
    }

    /// <summary>Adds lines to a real index and searches it. The lines are in the game's style.</summary>
    [Theory]
    [InlineData("What?", "What?|What are you doing?")]
    [InlineData("What??", "What?|What are you doing?")]
    [InlineData("doing? now", "What are you doing?")]
    [InlineData("sh?p", "The ship is ready.")]
    [InlineData("shi?s", "")]
    [InlineData("No", "No.")]
    [InlineData("the", "The ship is ready.")]
    [InlineData("the ready", "The ship is ready.")]
    [InlineData("Warning: combat", "Warning: Combat protocols active.")]
    [InlineData("\"warning: combat\"", "Warning: Combat protocols active.")]
    [InlineData("dialogue:ship", "The ship is ready.")]
    [InlineData("ship AND ready", "The ship is ready.")]
    [InlineData("?", "")]
    // Lucene's own patterns are parsed as written
    [InlineData("*:* NOT ship", "What?|What are you doing?|No.|Warning: Combat protocols active.")]
    [InlineData("/ships?/", "The ship is ready.")]
    [InlineData("comba*? OR sh?p", "The ship is ready.|Warning: Combat protocols active.")]
    public void FreeTextSearch_FindsTheLinesThatWereTyped(string search, string expected)
    {
        using var dir = new TempDir();
        using var index = Index(dir, "What?", "What are you doing?", "No.", "The ship is ready.", "Warning: Combat protocols active.");

        var found = index.FreeTextSearch(search, null, null).Select(line => line.Dialogue).Order(StringComparer.Ordinal);

        Assert.Equal(expected.Split('|', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal), found);
    }

    [Fact]
    public void FreeTextSearch_FindsAVoiceTypeInAnyCapitalLetters()
    {
        using var dir = new TempDir();
        using var index = new LuceneManager(Path.Combine(dir.Path, "index"));
        index.AddDocumentWithoutCommitting(new VoiceLine("1.wem", "Combat one", "Starfield.esm", "robotmodelageneric"));
        index.AddDocumentWithoutCommitting(new VoiceLine("2.wem", "Combat two", "Watchtower.esm", "RobotModelAGeneric"));
        index.AddDocumentWithoutCommitting(new VoiceLine("3.wem", "Combat three", "Watchtower.esm", "RobotModelB"));
        index.CommitWrites();

        Assert.Equal(["1.wem", "2.wem"], Files(index.FreeTextSearch("combat", null, "ROBOTMODELAGENERIC")));
        Assert.Equal(["2.wem"], Files(index.FreeTextSearch("combat", "Watchtower.esm", "robotmodelageneric")));
        Assert.Empty(index.FreeTextSearch("combat", null, "RobotModel"));
    }

    private static IEnumerable<string> Files(IEnumerable<VoiceLine> lines) => lines.Select(line => line.Filename).Order(StringComparer.Ordinal);

    private static LuceneManager Index(TempDir dir, params string[] dialogue)
    {
        var index = new LuceneManager(Path.Combine(dir.Path, "index"));
        foreach (var text in dialogue)
        {
            index.AddDocumentWithoutCommitting(new VoiceLine("a.wem", text, "Starfield.esm", "npcfx"));
        }

        index.CommitWrites();
        return index;
    }
}
