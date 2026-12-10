using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Analysis;
using Mutagen.Bethesda.Skyrim;

namespace HousecarlCore;

/// <summary>The light (ESL) flag on a houseCARL patch: the window Mutagen gives for its header and masters, whether its
/// own records fit it, and the one write that sets or clears the flag with every FormID kept. Contract in
/// docs/architecture/write-path.md.</summary>
public static class LightFlag
{
    /// <summary>What a plugin's own records say about the light window.</summary>
    /// <param name="Low">The lowest object id Mutagen allows in a light plugin with this header and masters.</param>
    /// <param name="High">The highest, 0xFFF on Skyrim SE.</param>
    /// <param name="Own">How many records the plugin itself defines.</param>
    /// <param name="Highest">The highest own object id, null when it defines none.</param>
    /// <param name="Outside">How many own ids fall outside the window.</param>
    /// <param name="FirstOutside">The lowest of those, null when none.</param>
    public sealed record Fit(uint Low, uint High, int Own, uint? Highest, int Outside, uint? FirstOutside,
                             IReadOnlyList<string> NewWorldspaces, IReadOnlyList<string> NewInteriorCells)
    {
        /// <summary>Every own id sits in the window and the plugin adds no worldspace, so the flag can go on as it is.</summary>
        public bool Fits => Outside == 0 && NewWorldspaces.Count == 0;
    }

    /// <summary>Read <paramref name="mod"/>'s own records against Mutagen's light window for its header and masters.</summary>
    public static Fit Assess(ISkyrimModGetter mod)
    {
        var range = RecordCompactionCompatibilityDetection.GetSmallMasterRange(mod);
        uint low = range?.Min ?? 0x800, high = range?.Max ?? FormIdRange.EslWindowCeiling;
        low = Math.Max(low, mod.ModHeader.MasterReferences.Count > 0 ? 1u : FormIdRange.EslWindowFloor);
        int own = 0, outside = 0;
        uint? highest = null, firstOutside = null;
        foreach (var r in mod.EnumerateMajorRecords())
        {
            if (r.FormKey.ModKey != mod.ModKey) continue;
            own++;
            var id = r.FormKey.ID;
            if (highest is null || id > highest) highest = id;
            if (id >= low && id <= high) continue;
            outside++;
            if (firstOutside is null || id < firstOutside) firstOutside = id;
        }
        var worlds = mod.Worldspaces.Where(w => w.FormKey.ModKey == mod.ModKey).Select(Name).ToList();
        var cells = mod.Cells.Records.SelectMany(b => b.SubBlocks).SelectMany(s => s.Cells)
            .Where(c => c.FormKey.ModKey == mod.ModKey).Select(Name).ToList();
        return new Fit(low, high, own, highest, outside, firstOutside, worlds, cells);
    }

    static string Name(ISkyrimMajorRecordGetter r) => r.EditorID is { Length: > 0 } e ? $"{e} ({FormIdToken.Of(r.FormKey)})" : FormIdToken.Of(r.FormKey);

    static string Hex(uint id) => $"0x{id:X3}";

    /// <summary>The refusal a write into a light patch gets when it would put an own id past the window: nothing is written.</summary>
    public static string GrowthRefusal(string fileName, Fit fit)
        => $"houseCARL did not write '{fileName}', which is unchanged: it is flagged light (ESL), which holds its own records "
         + $"only at {Hex(fit.Low)}–{Hex(fit.High)}, and this write would put {fit.Outside} of its {fit.Own} at {Hex(fit.FirstOutside ?? 0)} "
         + $"and above; to keep building it, rebuild it as a full plugin "
         + "(every FormID stays as it is; it then takes a full load-order slot), then run this write again.";

}

/// <summary>A write into a light patch that would put an own id past its window; the message is the whole refusal.</summary>
public sealed class LightWindowExceededException(string message) : InvalidOperationException(message);
