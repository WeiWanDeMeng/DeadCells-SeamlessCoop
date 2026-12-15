using SeamlessCoop.Interface.ModuleInitializing;
using ModCore.Events;
using dc;
using dc.pr;
using ModCore.Mods;

namespace SeamlessCoop.Mobs.Levelinit;

internal sealed class Levelinit
{
    internal Levelinit() => Hook_Level.entitiesPostCreate += Levelinit_EntitiesPostCreate;

    private void Levelinit_EntitiesPostCreate(Hook_Level.orig_entitiesPostCreate orig, Level self)
    {
        orig(self);
        try
        {
            var purged = GhostHero.PurgeGhostKingsFromLevel(self);
            if (purged > 0)
                WorldSync.Instance?.Logger.Information("[NetMod] Purged {Count} GhostKing(s) after level create", purged);
        }
        catch (Exception ex)
        {
            WorldSync.Instance?.Logger.Warning("[NetMod] GhostKing purge after level create failed: {Message}", ex.Message);
        }
    }

}
