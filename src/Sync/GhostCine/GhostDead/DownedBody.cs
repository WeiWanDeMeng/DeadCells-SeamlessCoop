using dc.en;

namespace SeamlessCoop;

internal static class DownedBody
{
    // Only the two co-op visuals pass here. A downed player already has a
    // real hero in the save, and this temporary body has no reloadable cine.
    internal static void Initialize(HeroDeadCorpse body)
    {
        try
        {
            body.init();
            body._level.savedEntities.remove(body);
            body.cells = 0;
        }
        catch
        {
            Retire(body);
            throw;
        }
    }

    internal static void Retire(dc.Entity? visual)
    {
        if (visual == null) return;
        WorldSync.ReleaseTemporaryCameraTarget(visual);
        try { visual._level?.savedEntities?.remove(visual); } catch { }
        // Level.runEntitiesGC pairs dispose with unregisterEntity. Calling
        // dispose here would clear cd and dequeue the entity before unregister.
        try { if (!visual.destroyed) visual.destroy(); } catch { }
    }
}
