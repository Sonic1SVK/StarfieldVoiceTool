using System.Diagnostics;
using System.IO.Abstractions;
using System.Runtime.InteropServices;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Environments.DI;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Masters.DI;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Starfield;
using Mutagen.Bethesda.Strings;
using Noggog;

using Serilog;

using StarfieldVT.Core.Models;

namespace StarfieldVT.Core
{
    using VoiceType = Models.VoiceType;

    public class DialogueTreeBuilder
    {
        // reporting every quest floods the UI thread with thousands of updates
        private const int ProgressInterval = 25;

        private readonly VoiceLineTreeCacheManager _voiceLineTreeCacheManager = new VoiceLineTreeCacheManager();
        private readonly LuceneManager _luceneManager = LuceneManager.Instance();
        private int _lineCount = 0;
        private int _unvoicedCount = 0;

        public List<Master> BuildTree(string dataFolderPath, string gameFingerprint, bool includeAllModVoices,
            IProgress<EsmLoadingProgress> progress, CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                EnsureLinuxPluginsFile(dataFolderPath);

            var plugins = BuildLoadOrder(dataFolderPath);

            progress.Report(new EsmLoadingProgress { Message = "Reading voice archives..." });
            var wemMap = new VoiceArchiveManager(dataFolderPath, includeAllModVoices).BuildWemMap();

            var tree = new List<Master>();
            for (var i = 0; i < plugins.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var esm = plugins[i];
                var master = BuildMaster(esm.FileName, esm.Mod, i + 1, plugins.Count, wemMap, progress, cancellationToken);
                if (master != null)
                {
                    tree.Add(master);
                }
            }

            // commit the index before writing the cache, so a cache never exists without its index
            _luceneManager.CommitWrites();
            cancellationToken.ThrowIfCancellationRequested();
            Log.Information("Saving generated tree to cache");
            _voiceLineTreeCacheManager.SaveCurrentTree(tree, gameFingerprint);

            Log.Information("Found {LineCount} lines in {Seconds} seconds", _lineCount, stopwatch.Elapsed.TotalSeconds);
            return tree;
        }

        private Master? BuildMaster(string fileName, IStarfieldModGetter mod, int pluginNumber, int pluginCount,
            Dictionary<WemKey, List<WemFileReference>> wemMap, IProgress<EsmLoadingProgress> progress,
            CancellationToken cancellationToken)
        {
            Log.Information("Loading plugin {FileName}", fileName);
            _unvoicedCount = 0;
            var linesByVoiceType = new Dictionary<string, List<VoiceLine>>();
            var quests = mod.Quests.ToList();

            for (var questNumber = 1; questNumber <= quests.Count; questNumber++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var quest = quests[questNumber - 1];
                Log.Debug("Parsing quest {EditorId} in {FileName}", quest.EditorID, fileName);

                if (questNumber == 1 || questNumber % ProgressInterval == 0 || questNumber == quests.Count)
                {
                    progress.Report(new EsmLoadingProgress
                    {
                        EsmName = fileName,
                        PluginNumber = pluginNumber,
                        PluginCount = pluginCount,
                        Num = questNumber,
                        Total = quests.Count
                    });
                }

                foreach (var dt in quest.DialogTopics)
                {
                    Log.Debug("Parsing dialogue {Name} in {FileName}", dt.Name, fileName);
                    foreach (var resp in dt.Responses)
                    {
                        // responses without TROTs first, as before
                        foreach (var innerResp in resp.Responses.OrderBy(innerResp => innerResp.TROTs.Count > 0))
                        {
                            ProcessResponse(innerResp, fileName, linesByVoiceType, wemMap);
                        }
                    }
                }
            }

            if (_unvoicedCount > 0)
            {
                Log.Information(
                    "{Count} dialogue responses in {FileName} have no voice file (normal for player lines and unvoiced text)",
                    _unvoicedCount, fileName);
            }

            var voiceTypes = linesByVoiceType.Select(voiceType => new VoiceType
            {
                FromMaster = fileName,
                EditorId = voiceType.Key,
                VoiceLines = voiceType.Value
            }).OrderBy(voiceType => voiceType.EditorId).ToList();

            return voiceTypes.Count > 0 ? new Master(fileName, voiceTypes) : null;
        }

        private sealed record ModEntry(string FileName, IStarfieldModGetter Mod) : IDisposable
        {
            public void Dispose() => (Mod as IDisposable)?.Dispose();
        }

        /// <summary>
        /// Build load order and import mod overlays manually. We avoid GameEnvironmentBuilder because
        /// Mutagen 0.49 alpha needs a master-flags lookup for Starfield (full/medium/light masters);
        /// without it overlay creation fails with "Master flag lookup was not provided".
        /// </summary>
        private static List<ModEntry> BuildLoadOrder(string dataFolderPath)
        {
            var noPluginsTxt = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !File.Exists(GameFingerprint.PluginsTxtPath);
            var enabled = LoadOrder.GetLoadOrderListings(GameRelease.Starfield, dataFolderPath, throwOnMissingMods: false)
                .Where(listing => listing.Enabled)
                .Select(listing => listing.ModKey.FileName.String)
                .ToList();
            Log.Information("Load order has {Count} enabled plugins", enabled.Count);

            var unreadable = new List<string>();
            var onDisk = LoadOrderFallback.ReadDataFolderPlugins(dataFolderPath, unreadable);
            var kept = LoadOrderFallback.KeepLoadable(enabled, onDisk, out var notOnDisk, out var missingMasters,
                out var addedMasters);
            // unreadable plugins were logged when their header was read; they are on disk, not missing
            notOnDisk.RemoveAll(name => unreadable.Contains(name, StringComparer.OrdinalIgnoreCase));
            if (addedMasters.Count > 0)
            {
                Log.Information("Also loading {Plugins}: masters of enabled plugins that are in the Data folder " +
                                "but not in the load order (the game loads Creations from its content catalog)",
                    addedMasters);
            }
            if (notOnDisk.Count > 0)
            {
                Log.Warning("{Count} plugins in the load order are not in {DataFolder} and are skipped " +
                            "(Plugins.txt is shared by every Starfield install on this PC): {Plugins}",
                    notOnDisk.Count, dataFolderPath, notOnDisk);
            }
            foreach (var (plugin, master) in missingMasters)
            {
                if (unreadable.Contains(master, StringComparer.OrdinalIgnoreCase))
                    Log.Warning("Skipping {Plugin}: its master {Master} can't be read (see above)", plugin, master);
                else
                    Log.Warning("Skipping {Plugin}: master {Master} is not in the Data folder or loads after it", plugin, master);
            }

            var unlisted = noPluginsTxt ? LoadOrderFallback.FindUnlistedPlugins(onDisk, kept) : [];
            if (unlisted.Count > 0)
            {
                Log.Information("No Plugins.txt at {Path}; also reading {Plugins} from the Data folder",
                    GameFingerprint.PluginsTxtPath, unlisted);
            }

            var order = kept.Concat(unlisted).ToList();

            // Master-flags lookup is required for Starfield separated-master handling.
            var fs = new FileSystem();
            var styleReader = new KeyedMasterStyleReader(new GameReleaseInjection(GameRelease.Starfield), fs);
            var masterFlags = new Cache<IModMasterStyledGetter, ModKey>(x => x.ModKey);
            foreach (var name in onDisk.Keys)
            {
                var key = ModKey.FromFileName(name);
                var modPath = new ModPath(key, Path.Combine(dataFolderPath, name));
                if (!fs.File.Exists(modPath.Path)) continue;
                try { masterFlags.Add(((IKeyedMasterStyleReader)styleReader).ReadFrom(modPath)); }
                catch { /* unreadable masters are skipped; plugins depending on them were filtered above */ }
            }

            var param = new BinaryReadParameters() { MasterFlagsLookup = masterFlags, FileSystem = fs };
            var result = new List<ModEntry>();
            foreach (var name in order)
            {
                var key = ModKey.FromFileName(name);
                var modPath = new ModPath(key, Path.Combine(dataFolderPath, name));
                if (!fs.File.Exists(modPath.Path)) continue;
                try
                {
                    var mod = StarfieldMod.CreateFromBinaryOverlay(modPath, StarfieldRelease.Starfield, param);
                    result.Add(new ModEntry(name, mod));
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Skipping {Plugin}: failed to read mod overlay", name);
                }
            }
            return result;
        }

        private static void EnsureLinuxPluginsFile(string dataFolderPath)
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Environment.SetEnvironmentVariable("LocalAppData", localAppData);

            var pluginsDir = Path.Combine(localAppData, "Starfield");
            Directory.CreateDirectory(pluginsDir);
            var pluginsPath = Path.Combine(pluginsDir, "Plugins.txt");

            if (!File.Exists(pluginsPath))
            {
                Log.Information("Creating Plugins.txt for Linux at {Path}", pluginsPath);
                var plugins = new[] { "*.esm", "*.esp", "*.esl" }
                    .SelectMany(p => Directory.EnumerateFiles(dataFolderPath, p))
                    .Select(f => "*" + Path.GetFileName(f));
                File.WriteAllLines(pluginsPath, plugins);
            }
        }

        private void ProcessResponse(IDialogResponseGetter innerResp, string fileName,
            Dictionary<string, List<VoiceLine>> linesByVoiceType, Dictionary<WemKey, List<WemFileReference>> wemMap)
        {
            var wemFileName = VoicePaths.GetArchiveWemFileName(innerResp.WEMFile);
            if (!wemMap.TryGetValue(new WemKey(fileName, wemFileName), out var wemFileRefs))
            {
                // most responses without audio are player lines (the player is unvoiced), so this is expected
                Log.Debug("No voice file {WemFile} for {FileName}, continuing on.", wemFileName, fileName);
                _unvoicedCount++;
                return;
            }

            if (!innerResp.Text.TryLookup(Language.English, out var innerRespText) || innerRespText == null)
            {
                return;
            }

            foreach (var wemFile in wemFileRefs)
            {
                var voiceLine = new VoiceLine(wemFile.WemPath, innerRespText, fileName, wemFile.VoiceType);
                if (!linesByVoiceType.TryGetValue(wemFile.VoiceType, out var lines))
                {
                    lines = [];
                    linesByVoiceType.Add(wemFile.VoiceType, lines);
                }

                lines.Add(voiceLine);
                _luceneManager.AddDocumentWithoutCommitting(voiceLine);
                _lineCount++;
            }
        }
    }
}
