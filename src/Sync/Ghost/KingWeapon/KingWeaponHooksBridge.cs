using System.Diagnostics;
using dc.tool;
using dc.tool.weap;
using ModCore.Utilities;
using SeamlessCoop.Ghost;

namespace SeamlessCoop;

public partial class WorldSync
{
    private const double LocalAttackRepeatBlockSeconds = 0.06;
    private const double LocalInterruptRepeatBlockSeconds = 0.06;
    private long _lastLocalAttackSendTicks;
    private string _lastLocalAttackKey = string.Empty;
    private long _lastLocalInterruptSendTicks;
    private string _lastLocalInterruptKey = string.Empty;
    private (InventItem Item, string Kind, int Slot, int PermanentId, int? Ammo)? _pendingLocalSwing;
    private readonly HashSet<string> _visualOnlyLocalWeaponNotices = new(StringComparer.OrdinalIgnoreCase);

    private void FlushLocalSwing()
    {
        if(_pendingLocalSwing is not { } swing) return;
        _pendingLocalSwing = null;
        if(_localFakeDead || IsRemoteKingTransitionActive ||
           _net is not { IsAlive: true, HasRemote: true } net ||
           GetLiveLocalHero() is not { } hero ||
           !SameRuntimeObject(hero.inventory?.getEquippedWeaponOn(swing.Slot), swing.Item))
            return;
        if(_lastAnimSent == "idle" && hero.spr?.groupName?.ToString() == "idle") return;
        var shot = NetNode.ShotVisual.None;
        if(swing.Item.affixes is { length: > 0 })
        {
            if(swing.Item.hasAffix("Pierce".AsHaxeString())) shot |= NetNode.ShotVisual.Pierce;
            if(swing.Item.hasAffix("SuperPierce".AsHaxeString())) shot |= NetNode.ShotVisual.SuperPierce;
            if(swing.Kind == "Starfury" && swing.Item.hasAffix("DoubleBullets".AsHaxeString()))
                shot |= NetNode.ShotVisual.DoubleStars;
        }
        net.SendAttack(swing.Kind, swing.Slot, swing.PermanentId, swing.Ammo, shot: shot);
    }

    internal InventItem NotifyInventoryAddFromKingWeaponHooks(Hook_Inventory.orig_add orig, Inventory self, InventItem i)
    {
        if(_inventorySyncGuard)
            return orig(self, i);

        var result = orig(self, i);

        if(_netRole != NetRole.None && IsLocalInventory(self))
            SendEquippedWeapons(self);

        return result;
    }

    internal bool NotifyInventoryEquipFromKingWeaponHooks(Hook_Inventory.orig_equip orig, Inventory self, InventItem i)
    {
        var result = orig(self, i);
        if(_inventorySyncGuard)
            return result;
        if(!IsLocalInventory(self))
            return result;
        SendEquippedWeapons(self);
        return result;
    }

    internal void NotifyInventorySwapWeaponsFromKingWeaponHooks(Hook_Inventory.orig_swapWeapons orig, Inventory self)
    {
        orig(self);
        if(_inventorySyncGuard)
            return;
        if(!IsLocalInventory(self))
            return;
        SendEquippedWeapons(self);
    }

    internal void NotifyInventoryReplaceFromKingWeaponHooks(Hook_Inventory.orig_replace orig, Inventory self, InventItem by, InventItem oldPos)
    {
        orig(self, by, oldPos);
        if(_inventorySyncGuard)
            return;
        if(!IsLocalInventory(self))
            return;
        SendEquippedWeapons(self);
    }

    internal void NotifyLocalWeaponPrepareFromKingWeaponHooks(Weapon self)
    {
        if(_netRole == NetRole.None || self == null || me == null || KingWeaponSupport.IsInKingContext)
            return;

        if(!ReferenceEquals(self.owner, me))
            return;

        var item = self.item;
        if(item == null || !TryGetWeaponKindId(item, out var kindId) || string.IsNullOrWhiteSpace(kindId))
            return;

        // Let the sender run the skill. Peers receive the body animation and, for
        // Lightning, each short-lived arc separately from the authoritative hits.
        if(SeamlessCoop.Ghost.KingWeaponSupport.RequiresVisualOnlyRemoteReplay(kindId, self, out var visualOnlyReason))
        {
            _pendingLocalSwing = null;
            LogVisualOnlyLocalWeaponOnce(kindId!, self, visualOnlyReason);
            _visualOnlyWeaponAnimUntilTicks = Stopwatch.GetTimestamp() +
                                              (long)(Stopwatch.Frequency * 1.75);
            // Clear the body-animation dedupe so the first vanilla charge/swing frame is sent even
            // when it happens to reuse the last animation name.
            _lastAnimSent = null;
            _lastAnimQueueSent = null;
            _lastAnimGSent = null;
            return;
        }

        var slot = ResolveWeaponSlotForSend(me.inventory, item, kindId!);
        if(slot < 0)
            return;

        var now = Stopwatch.GetTimestamp();
        var attackKey = $"{kindId}|{slot}|{item.permanentId}";
        var minRepeatTicks = (long)(Stopwatch.Frequency * LocalAttackRepeatBlockSeconds);
        if(_lastLocalAttackSendTicks != 0 &&
           now - _lastLocalAttackSendTicks < minRepeatTicks &&
           string.Equals(_lastLocalAttackKey, attackKey, StringComparison.Ordinal))
            return;
        _lastLocalAttackSendTicks = now;
        _lastLocalAttackKey = attackKey;

        // If both hands start on one frame, only the final swing reaches
        // the screen. Coalesce before retries can separate those messages.
        _pendingShieldPose = null;
        _pendingLocalSwing = (item, kindId!, slot, item.permanentId, GetWeaponAmmoForSync(item));
        _visualOnlyWeaponAnimUntilTicks = 0;
        // Attack poses travel via ATK, not ANIM. Invalidate the idle dedupe cache so a standing
        // re-idle after the swing is actually sent to peers.
        _lastAnimSent = null;
        _lastAnimQueueSent = null;
        _lastAnimGSent = null;
    }

    internal void NotifyLocalWeaponInterruptFromKingWeaponHooks(Weapon self)
    {
        if(_netRole == NetRole.None || self == null || me == null || KingWeaponSupport.IsInKingContext)
            return;

        if(!ReferenceEquals(self.owner, me))
            return;

        var item = self.item;
        if(item == null || !TryGetWeaponKindId(item, out var kindId) || string.IsNullOrWhiteSpace(kindId))
            return;

        if(_pendingLocalSwing is { } swing && SameRuntimeObject(swing.Item, item))
            _pendingLocalSwing = null;
        if(SeamlessCoop.Ghost.KingWeaponSupport.RequiresVisualOnlyRemoteReplay(kindId, self, out var visualOnlyReason))
        {
            LogVisualOnlyLocalWeaponOnce(kindId!, self, visualOnlyReason);
            return;
        }

        var slot = ResolveWeaponSlotForSend(me.inventory, item, kindId!);
        if(slot < 0)
            return;

        var now = Stopwatch.GetTimestamp();
        var interruptKey = $"{kindId}|{slot}|{item.permanentId}";
        var minRepeatTicks = (long)(Stopwatch.Frequency * LocalInterruptRepeatBlockSeconds);
        if(_lastLocalInterruptSendTicks != 0 &&
           now - _lastLocalInterruptSendTicks < minRepeatTicks &&
           string.Equals(_lastLocalInterruptKey, interruptKey, StringComparison.Ordinal))
            return;

        _lastLocalInterruptSendTicks = now;
        _lastLocalInterruptKey = interruptKey;

        var ammo = GetWeaponAmmoForSync(item);
        _net?.SendAttack(kindId!, slot, item.permanentId, ammo, RemoteAttackAction.Interrupt);
    }

    internal void NotifyLocalBowShotFromKingWeaponHooks(BaseBow self)
    {
        if(_netRole == NetRole.None || self == null || me == null || KingWeaponSupport.IsInKingContext)
            return;
        if(!ReferenceEquals(self.owner, me))
            return;

        NotifyLocalAmmoChangedFromKingWeaponHooks(self.item);
    }

    internal void NotifyLocalAmmoChangedFromKingWeaponHooks(InventItem? item)
    {
        if(_netRole == NetRole.None || item == null || me == null)
            return;

        if(!TryGetWeaponKindId(item, out var kindId) || string.IsNullOrWhiteSpace(kindId))
            return;

        var inv = me.inventory;
        if(inv == null)
            return;

        var slot = ResolveWeaponSlotForSend(inv, item, kindId!);
        if(slot < 0)
        {
            SendEquippedWeapons(inv);
            return;
        }

        var ammo = GetWeaponAmmoForSync(item);
        _net?.SendInventoryWeapon(kindId!, slot, item.permanentId, ammo);
    }

    private void LogVisualOnlyLocalWeaponOnce(string kindId, Weapon weapon, string reason)
    {
        var runtimeName = string.Empty;
        try
        {
            runtimeName = weapon?.GetType().FullName ?? weapon?.GetType().Name ?? string.Empty;
        }
        catch
        {
        }

        var key = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{kindId}|{runtimeName}|{reason}");

        if(!_visualOnlyLocalWeaponNotices.Add(key))
            return;

        Logger.Information(
            "[NetMod][RemoteWeaponGuard] local vanilla weapon kept remote-visual-only kind={Kind} runtime={Runtime} reason={Reason}",
            kindId,
            runtimeName,
            reason);
    }

    private static int ResolveWeaponSlotForSend(Inventory? inv, InventItem item, string kindId)
    {
        if(inv == null)
            return -1;

        // Two starting items can both report -1 or 0. Prefer the actual
        // equipped object, including when both slots contain the same kind.
        var w0 = inv.getEquippedWeaponOn(0);
        var w1 = inv.getEquippedWeaponOn(1);
        if(SameRuntimeObject(w0, item)) return 0;
        if(SameRuntimeObject(w1, item)) return 1;
        if(item.permanentId > 0)
        {
            if(w0?.permanentId == item.permanentId && IsWeaponKindMatch(w0, kindId)) return 0;
            if(w1?.permanentId == item.permanentId && IsWeaponKindMatch(w1, kindId)) return 1;
        }
        // Backpack attacks and callbacks from replaced items have no hand slot.
        return -1;
    }
}
