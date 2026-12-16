using dc.hl.types;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Core.Constants;
using BodyInfo = Hashlink.Virtuals.virtual_colorMap_consoleCmdId_glowData_group_head_incompatibleHeads_item_model_onlyDefaultHead_scarfBlendMode_scarfs_;
using HeadInfo = Hashlink.Virtuals.virtual_atlas_glowData_item_particleEffects_properties_;

namespace SeamlessCoop.KingHead;

internal static class HeadSkinData
{
    private static T? Row<T>(ArrayObj items, int index) where T : HaxeVirtual
    {
        object? row = items.getDyn(index);
        return row as T ?? (row as HaxeDynObj)?.ToVirtual<T>();
    }

    // Hero.initColorMap uses skin.head for the entire extra layer, including the
    // flame particles. Keep the selected head cached while an outfit hides it.
    internal static string? ResolveOverlay(BodyInfo? body, string? selected)
    {
        if (body == null)
            return selected ?? GameConstants.DefaultHeadSkin;

        bool excluded = false;
        if (body.head && !body.onlyDefaultHead && selected != GameConstants.DefaultHeadSkin)
        {
            var blocked = body.incompatibleHeads;
            for (int i = 0; blocked != null && i < blocked.length; i++)
            {
                var entry = Row<virtual_head_>(blocked, i);
                if (entry != null && string.Equals(entry.head?.ToString(), selected, StringComparison.Ordinal))
                {
                    excluded = true;
                    break;
                }
            }
        }

        return SelectOverlay(selected, body.head, body.onlyDefaultHead, excluded);
    }

    internal static string? SelectOverlay(string? selected, bool separateHead, bool onlyDefault, bool excluded)
    {
        if (!separateHead)
            return null;
        return onlyDefault || excluded || string.IsNullOrWhiteSpace(selected)
            ? GameConstants.DefaultHeadSkin
            : selected;
    }

    // HEADANIM may arrive after a change of outfit. Multiple heads share an
    // atlas, so an animation present in the atlas can still belong to another head.
    internal static bool AllowsAnimation(dc.tool.HeroHead head, string anim)
    {
        var part = head.customHeadInf;
        if (part == null) return false;
        if (part.baseSpr?.ToString() == anim) return true;
        var modes = part.anims;
        for (int i = 0; modes != null && i < modes.length; i++)
        {
            var mode = Row<virtual_mode_states_transitions_>(modes, i);
            var states = mode?.states;
            for (int j = 0; states != null && j < states.length; j++)
                if (Row<virtual_animId_animSpd_state_>(states, j)?.animId?.ToString() == anim)
                    return true;

            var transitions = mode?.transitions;
            for (int j = 0; transitions != null && j < transitions.length; j++)
                if (Row<virtual_animId_animSpd_from_to_>(transitions, j)?.animId?.ToString() == anim)
                    return true;
        }
        return false;
    }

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
