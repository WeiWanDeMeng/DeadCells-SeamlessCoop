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

    internal static GearData Capture(ItemDrop drop)
    {
        var item = drop.item;
        return new(item.getItemKind().ToString(), item.getRawItemLevel(), item.ammo, item.overridedMoneyValue,
            ReadAffixes(item.affixes), ReadAffixes(item.inactiveAffixes), drop.allowSale);
    }

    internal static InventItem? Restore(GearData gear)
    {
        if (!gear.Valid()) return null;
        var key = gear.Kind.AsHaxeString();
        var row = (Data.Class.item?.resolve(key, true) as HaxeDynObj)?.ToVirtual<ItemRow>();
        if (row?.id?.ToString() != gear.Kind || row.group is < 0 or > 7) return null;
        if (row.dlc != null && !string.IsNullOrEmpty(row.dlc.ToString()))
        {
            var dlc = _DLC.s_getEnumFromCdbId(row.dlc);
            if (dlc == null || (DLC.Class.installMask & (1 << dlc.RawIndex)) == 0) return null;
        }
        foreach (var affix in gear.Affixes.Concat(gear.Inactive))
            if (Data.Class.affix.resolve(affix.AsHaxeString(), true) == null) return null;

        var item = _InventItem.s_fromItem(key, gear.Level);
        if (!Equipment(item)) return null;
        // Restore the exact lists in their original order. addAffix would change
        // ammo, propagate modifiers to paired items and run local random rolls.
        item.affixes.resize(0);
        foreach (var affix in gear.Affixes) item.affixes.push(affix.AsHaxeString());
        item.inactiveAffixes.resize(0);
        foreach (var affix in gear.Inactive) item.inactiveAffixes.push(affix.AsHaxeString());
        item.ammo = gear.Ammo;
        item.overridedMoneyValue = gear.Value;
        return item;
    }
}
