using dc;
using dc.en.inter;
using dc.hl.types;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using ItemRow = Hashlink.Virtuals.virtual_ambiantDesc_castCD_cellCost_commonProps_dlc_droppable_gameplayDesc_group_icon_id_legendAffixes_moneyCost_name_props_synergy_tags_tier1_tier2_;

namespace SeamlessCoop;

internal static class GearItems
{
    internal static bool Equipment(InventItem? item) =>
        item?.kind is InventItemKind.Weapon or InventItemKind.Active or InventItemKind.Talisman;

    private static string[] ReadAffixes(ArrayObj? values)
    {
        var result = new string[values?.length ?? 0];
        for (int i = 0; i < result.Length; i++)
            result[i] = values!.getDyn(i)?.ToString() ?? "";
        return result;
    }

    private static GearRoll ReadRoll(InventItem item) =>
        new(item.getItemKind().ToString(), item.getRawItemLevel(), item.ammo, item.overridedMoneyValue,
            ReadAffixes(item.affixes), ReadAffixes(item.inactiveAffixes));

    internal static GearData Capture(ItemDrop drop)
    {
        var item = drop.item;
        return new(ReadRoll(item), drop.allowSale, item.get_pairedItem() is { } pair ? ReadRoll(pair) : null);
    }

    private static bool Available(GearRoll gear)
    {
        var key = gear.Kind.AsHaxeString();
        var row = (Data.Class.item?.resolve(key, true) as HaxeDynObj)?.ToVirtual<ItemRow>();
        if (row?.id?.ToString() != gear.Kind || row.group is < 0 or > 7) return false;
        if (row.dlc != null && !string.IsNullOrEmpty(row.dlc.ToString()))
        {
            var dlc = _DLC.s_getEnumFromCdbId(row.dlc);
            if (dlc == null || (DLC.Class.installMask & (1 << dlc.RawIndex)) == 0) return false;
        }
        foreach (var affix in gear.Affixes.Concat(gear.Inactive))
            if (Data.Class.affix.resolve(affix.AsHaxeString(), true) == null) return false;
        return true;
    }

    private static void ApplyRoll(InventItem item, GearRoll gear)
    {
        // Restore the exact lists in their original order. addAffix would change
        // ammo, propagate modifiers to paired items and run local random rolls.
        item.affixes.resize(0);
        foreach (var affix in gear.Affixes) item.affixes.push(affix.AsHaxeString());
        item.inactiveAffixes.resize(0);
        foreach (var affix in gear.Inactive) item.inactiveAffixes.push(affix.AsHaxeString());
        item.ammo = gear.Ammo;
        item.overridedMoneyValue = gear.Value;
    }

    internal static InventItem? Restore(GearData gear)
    {
        if (!gear.Valid() || !Available(gear.Main)) return null;
        var item = _InventItem.s_fromItem(gear.Main.Kind.AsHaxeString(), gear.Main.Level);
        if (!Equipment(item) || item.hasTag("DualWeaponOffhand".AsHaxeString())) return null;
        // createPairedItem uses the local item definition and binds both directions.
        // A direct pickup with empty weapon slots never opens the replacement dialog
        // that would otherwise try to repair an unpaired weapon by cloning its base.
        var pair = item.createPairedItem();
        if (gear.Offhand is { } other)
        {
            if (pair == null || pair.getItemKind().ToString() != other.Kind || !Available(other)) return null;
            pair.setItemLevel(other.Level);
            ApplyRoll(pair, other);
        }
        else if (pair != null) return null;
        ApplyRoll(item, gear.Main);
        return item;
    }
}
