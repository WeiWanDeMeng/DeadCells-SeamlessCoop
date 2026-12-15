using dc.en;
using dc.en.inter;

namespace SeamlessCoop;

public partial class WorldSync
{
    private Hero? _rescueFocus;
    private bool _rescueKeyHeld;

    private static bool IsGearDrop(dc.Entity? target) =>
        target is ItemDrop { destroyed: false } drop && GearItems.Equipment(drop.item);

    private void InstallRescuePriority()
    {
        // Let the game choose the nearest object as usual. Intercept only the
        // equipment it would actually focus, before onFocus builds its tooltip.
        Hook_Hero.setFocus += (orig, hero, target) =>
        {
            if (_rescueFocus != null && SameRuntimeObject(hero, _rescueFocus) && IsGearDrop(target))
            {
                if (hero.focused != null) hero.clearFocus();
                return;
            }
            orig(hero, target);
        };
        Hook_Hero.updateInteraction += UpdateRescueInteraction;
    }

    private void UpdateRescueInteraction(Hook_Hero.orig_updateInteraction orig, Hero hero)
    {
        if ((_remoteDowned.Count == 0 && !_rescueKeyHeld) || _localFakeDead ||
            _net is not { IsAlive: true } || !SameRuntimeObject(hero, me))
        {
            orig(hero);
            return;
        }

        var reserve = _remoteDowned.Count > 0 && (_rescueHold.Pending || HasReviveFlask(hero)) &&
                      FindNearestReviveTarget() != null;
        // A held activate key can also recycle an item or empty the backpack
        // after the revive completes. Require a fresh press for either action.
        _rescueKeyHeld = (reserve || _rescueKeyHeld) && ReviveInput.IsReviveHoldInputDown(hero);
        if (!reserve && !_rescueKeyHeld)
        {
            orig(hero);
            return;
        }

        var prior = _rescueFocus;
        var input = hero.controller;
        bool lockHere = _rescueKeyHeld && input is { manualLock: false } &&
                        (hero.focused == null || IsGearDrop(hero.focused));
        try
        {
            _rescueFocus = hero;
            // updateInteraction skips setFocus when the same drop was already
            // selected before the teammate fell or the flask was replenished.
            if (IsGearDrop(hero.focused)) hero.clearFocus();
            if (lockHere) input!.manualLock = true;
            orig(hero);
        }
        finally
        {
            if (lockHere) input!.manualLock = false;
            _rescueFocus = prior;
        }
    }
}
