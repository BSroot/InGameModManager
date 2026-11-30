using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using InGameModBrowser.Shared;
using Mono.Cecil;

namespace InGameModBrowser.Patcher
{
    /// <summary>
    /// BepInEx preloader patcher. It patches nothing; it only uses the preloader's early hook to apply
    /// mod changes queued by the in-game browser while no plugin files are loaded (and so not locked).
    /// </summary>
    public static class PendingChangesPatcher
    {
        public static IEnumerable<string> TargetDLLs { get; } = Array.Empty<string>();

        public static void Initialize()
        {
            var log = Logger.CreateLogSource("InGameModManager.Patcher");
            try
            {
                PendingChanges.ApplyAll(Paths.BepInExRootPath, log.LogInfo, log.LogWarning);
            }
            catch (Exception e)
            {
                log.LogError($"Failed to apply pending mod changes: {e}");
            }
            finally
            {
                Logger.Sources.Remove(log);
            }
        }

        public static void Patch(AssemblyDefinition assembly) { }
    }
}
