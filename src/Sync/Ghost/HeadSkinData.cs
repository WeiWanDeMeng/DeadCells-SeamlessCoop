using dc.hl.types;
using ModCore.Utilities;
using HeadInfo = Hashlink.Virtuals.virtual_atlas_glowData_item_particleEffects_properties_;

namespace SeamlessCoop.KingHead;

internal static class HeadSkinData
{
    // Fresh CDB lists are ArrayDyn wrappers. After the game reads a row through
    // its typed interface the same fields may already be ArrayObj, even for BaseFlame.
    internal static ArrayObj? Objects(object? value) => value switch
    {
        ArrayObj objects => objects,
        ArrayDyn { array: ArrayObj objects } => objects,
        _ => null
    };

    internal static HeadInfo? Find(string? id)
    {
        var rows = WorldSync.customHeads;
        if (string.IsNullOrWhiteSpace(id) || rows?.array == null)
            return null;

        for (int i = 0; i < rows.get_length(); i++)
        {
            var row = rows.getDyn(i);
            if (row is null || !id.Equals((string?)row.item?.ToString(), StringComparison.Ordinal))
                continue;

            // Pass all three lists intact. Empty lists are valid, including the
            // zero sprite parts of the default flame. Never index an empty list.
            var parts = Objects((object?)row.properties);
            var glow = Objects((object?)row.glowData);
            var effects = Objects((object?)row.particleEffects);
            if (parts == null || glow == null || effects == null)
                return null;

            return new HeadInfo
            {
                item = id.AsHaxeString(),
                atlas = row.atlas as dc.String ?? "customHead".AsHaxeString(),
                properties = parts,
                glowData = glow,
                particleEffects = effects
            };
        }
        return null;
    }
}
