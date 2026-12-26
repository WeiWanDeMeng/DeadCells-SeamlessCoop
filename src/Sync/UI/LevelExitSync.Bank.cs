using dc;
using MobSync = SeamlessCoop.Mobs.MobsSynchronization.MobsSynchronization;
using dc.en;
using dc.en.inter;
using dc.en.inter.exit;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using NextLevel = Hashlink.Virtuals.virtual_gates_level_;
using LevelRow = Hashlink.Virtuals.virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_;

namespace SeamlessCoop.MultiplayerModUI.LevelExit;

public partial class LevelExitSync
{
    private static (int X, int Y) ExitCell(Entity entity)
    {
        // The boat bobs across a tile boundary independently on each peer.
        // Keep its vote, lookup and commit at the mooring, even before boarding.
        if (entity is FisherBarqueExit boat)
            return (boat.cx, (int)System.Math.Floor(boat.baseY / 24.0));
        // A new proxy can first see the chest after its opening jump. Only
        // votes use this key. Proximity and markers track the actual chest.
        return entity is BankEntrance ? NetNode.ExitReadyState.BankVoteCell : (entity.cx, entity.cy);
    }

    private static string ExitKey(Entity entity)
    {
        var cell = ExitCell(entity);
        return BuildDoorKey(cell.X, cell.Y, MobSync.MobRoom(entity._level));
    }

    private void ActivateBank(Hook_BankEntrance.orig_onActivate orig, BankEntrance chest, Hero by, bool auto)
    {
        if (LobbySession.NetRef is not { IsAlive: true, HasRemote: true } net || chest.isLock)
        {
            orig(chest, by, auto);
            return;
        }
        if (!WorldSync.SameRuntimeObject(by, WorldSync.me) || WorldSync.IsLocalPlayerDowned() ||
            WorldSync.IsMainLevelTransitionActive || _transitionDoorKey.Length != 0 ||
            !IsEntityInsideExitCircle(by, chest) || chest._level.game.hasCinematic()) return;

        if (!chest.isOpen)
        {
            // Opening is a local animation. Vanilla also scans this player's
            // visited biomes here and throws if none qualify. Defer that part.
            _ = new dc.cine.BankEntering(by, chest, false);
            return;
        }
        if (net.IsHost && BankRoute(chest, null) == null)
        {
            SeamlessCoop.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(
                Tr.Of("当前没有可供银行替代的关卡，请选择其他出口。", "The Bank is unavailable right now, choose another exit.", "Банк сейчас недоступен, выберите другой выход."), 4.0, 1.0);
            return;
        }
        // A stationary player can still have the nearest ordinary exit cached
        // from before the opening animation made the chest available.
        InvalidateNearestExitCache();
        HandleExitTargetActivate(chest, by, () => EnterBank(chest, by), null);
    }

    // Host follows the original depth and loot ordering. Guests validate the
    // chosen biome against the same map data, regardless of personal visits.
    private static dc.String? BankRoute(BankEntrance chest, string? required)
    {
        var level = chest._level;
        var source = level.map.id;
        if (source.ToString() is "T_PrisonDepths" or "T_PrisonCorrupt")
        {
            var fixedRoute = source.ToString()[2..];
            return required == null || required == fixedRoute ? fixedRoute.AsHaxeString() : null;
        }

        static LevelRow? Row(object? value) => value as LevelRow ?? (value as HaxeDynObj)?.ToVirtual<LevelRow>();
        var data = Data.Class.level;
        var from = Row((object?)data.byId.get(source));
        if (from == null || data.all is not { } rows) return null;

        // Transition.checkForBank uses the destination's depth. Some DLC
        // transition rows have a placeholder depth. Keep a real onward route
        // in case the world has a chest but no matching personal visit yet.
        LevelRow? onward = null;
        if (from.nextLevels is { } routes)
        {
            for (int i = 0; i < routes.length; i++)
            {
                var value = (object?)routes.getDyn(i);
                var route = value as NextLevel ?? (value as HaxeDynObj)?.ToVirtual<NextLevel>();
                if (route?.level is not { } id || Row((object?)data.byId.get(id)) is not { group: 0 } destination ||
                    destination.id?.ToString() == "Bank") continue;
                onward = destination;
                break;
            }
        }
        var depth = onward?.worldDepth ?? from.worldDepth + 1;
        LevelRow? best = null;
        for (int i = 0; i < rows.get_length(); ++i)
        {
            var row = Row((object?)rows.getDyn(i));
            if (row == null || row.group != 0 || row.worldDepth != depth || row.id?.ToString() == "Bank") continue;
            if (required != null)
            {
                if (required == row.id?.ToString()) return row.id;
                continue;
            }
            if (!level.game.user.userStats.hasSeenLevel(row.id)) continue;
            if (best == null || row.tripleUps > best.tripleUps ||
                row.tripleUps == best.tripleUps && row.baseLootLevel > best.baseLootLevel) best = row;
        }
        return required == null ? best?.id ?? onward?.id : null;
    }

    private static bool PrepareBank(BankEntrance chest, string? required)
    {
        if (chest.isLock || (!chest.isOpen && !WorldSync.IsLocalPlayerDowned()) ||
            BankRoute(chest, required) is not { } replacement) return false;
        var level = chest._level;
        level.game.data.hasBankAppeared = true;
        level.game.data.bankEntranceLevel = level.map.id;
        level.game.data.bankReplacedLevel = replacement;
        return true;
    }

    private static void EnterBank(BankEntrance chest, Hero hero)
    {
        if (!chest.isOpen) chest.open(hero);
        chest._level.redrawWorldMap();
        _ = new dc.cine.BankEntering(hero, chest, true);
    }
}
