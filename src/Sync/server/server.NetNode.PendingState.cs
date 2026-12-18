using System;
using System.Collections.Generic;

using SeamlessCoop.Interaction;

public sealed partial class NetNode
{
    private sealed class PendingQueue<T>
    {
        private readonly int _maxCount;
        private List<T> _items = new();
        internal long DroppedCount { get; private set; }
        internal bool HasItems => _items.Count != 0;

        internal PendingQueue(int maxCount)
        {
            _maxCount = Math.Max(1, maxCount);
        }

        internal void Clear() => _items.Clear();

        internal int RemoveAll(Predicate<T> match) => _items.RemoveAll(match);

        internal void AddBounded(T item, int maxCount)
        {
            if (_items.Count >= _maxCount)
            {
                DroppedCount += _items.Count - _maxCount + 1;
                _items.RemoveRange(0, _items.Count - _maxCount + 1);
            }
            _items.Add(item);
        }

        internal void AppendBounded(IReadOnlyList<T> items, int maxCount)
        {
            if (items == null || items.Count == 0)
                return;

            var firstIncoming = Math.Max(0, items.Count - _maxCount);
            var incomingCount = items.Count - firstIncoming;
            var overflow = _items.Count + incomingCount - _maxCount;
            if (overflow > 0)
            {
                DroppedCount += overflow;
                if (overflow >= _items.Count)
                    _items.Clear();
                else
                    _items.RemoveRange(0, overflow);
            }

            for (var i = firstIncoming; i < items.Count; i++)
                _items.Add(items[i]);
        }

        internal bool TryConsume(out List<T> snapshot)
        {
            if (_items.Count == 0)
            {
                snapshot = EmptyListCache<T>.Instance;
                return false;
            }

            snapshot = _items;
            _items = RentConsumedList<T>(snapshot.Count);
            return true;
        }
    }

    private sealed class PendingMoves
    {
        private List<MobMoveSnapshot> _items = new();
        private readonly Dictionary<(int Generation, int Index), int> _slots = new();

        internal void Clear()
        {
            _items.Clear();
            _slots.Clear();
        }

        internal void Upsert(MobMoveSnapshot value)
        {
            var key = (value.Generation, value.Index);
            if (_slots.TryGetValue(key, out var slot))
            {
                var previous = _items[slot];
                var position = value.Time >= previous.Time ? value : previous;
                _items[slot] = position with { Animation = previous.Animation.Merge(value.Animation) };
                return;
            }

            if (_items.Count >= PendingMobMoveLimit) Clear();

            _slots[key] = _items.Count;
            _items.Add(value);
        }

        internal bool TryConsume(out List<MobMoveSnapshot> snapshot)
        {
            if (_items.Count == 0)
            {
                snapshot = EmptyListCache<MobMoveSnapshot>.Instance;
                return false;
            }

            snapshot = _items;
            _items = RentConsumedList<MobMoveSnapshot>(snapshot.Count);
            _slots.Clear();
            return true;
        }
    }

    private readonly PendingQueue<RemoteAttack> _pendingAttacks = new(PendingAttackLimit);

    // Weapon, inventory and pose messages arrive in order, but the renderer
    // drains the three queues separately. Drop obsolete starts before that
    // split. A late interrupt must never cancel a different item or player.
    private void DiscardFinishedSwingsLocked(int id) =>
        _pendingAttacks.RemoveAll(a => a.Id == id && a.IsWeapon && a.Action == RemoteAttackAction.Attack);

    private void DiscardReplacedWeaponLocked(int id, int slot, string kind, int permanentId) =>
        _pendingAttacks.RemoveAll(a => a.Id == id && a.IsWeapon && a.Slot == slot &&
                                      !a.MatchesItem(slot, kind, permanentId));

    private void DiscardSupersededSwingsLocked(RemoteAttack next) =>
        _pendingAttacks.RemoveAll(a => a.Id == next.Id && a.IsWeapon &&
            (next.Action == RemoteAttackAction.Interrupt
                ? a.MatchesItem(next.Slot, next.Kind, next.PermanentId)
                : a.Action == RemoteAttackAction.Interrupt || !a.MatchesItem(next.Slot, next.Kind, next.PermanentId)));

    private readonly PendingQueue<MobStateSnapshot> _pendingMobStates = new(PendingMobStateLimit);
    private readonly PendingMoves _pendingMobMoves = new();
    private readonly PendingQueue<MobHit> _pendingMobHits = new(PendingMobHitLimit);
    private readonly PendingQueue<MobDie> _pendingMobDies = new(PendingMobDieLimit);
    private readonly PendingQueue<MobAttack> _pendingMobAttacks = new(PendingMobAttackLimit);
    private readonly PendingQueue<MobDraw> _pendingMobDraws = new(PendingMobDrawLimit);
    private readonly PendingQueue<MobRegistryEntry> _pendingMobRegistry = new(PendingMobStateLimit);
    private readonly PendingQueue<ExitReadyState> _pendingExitReadyStates = new(PendingControlStateLimit);
    private readonly PendingQueue<ExitTransitionCommit> _pendingExitTransitionCommits = new(PendingControlStateLimit);
    private HostSpawnAnchor? _latestHostSpawnAnchor;
    private readonly PendingQueue<PlayerDownState> _pendingPlayerDownStates = new(PendingControlStateLimit);
    private readonly PendingQueue<PlayerReviveRequest> _pendingPlayerReviveRequests = new(PendingControlStateLimit);
    private readonly PendingQueue<string> _pendingBossCineLevelIds = new(PendingBossCineLimit);
    private readonly PendingQueue<BossHeroTeleportEvent> _pendingBossHeroTeleports = new(PendingInteractionLimit);
    private readonly PendingQueue<InterDoorEvent> _pendingInterDoorEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterElevatorEvent> _pendingInterElevatorEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterPressurePlateEvent> _pendingInterPressurePlateEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterTreasureChestEvent> _pendingInterTreasureChestEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterVineLadderEvent> _pendingInterVineLadderEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterTeleportEvent> _pendingInterTeleportEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterBreakableGroundEvent> _pendingInterBreakableGroundEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterBossRuneUpdateCellsEvent> _pendingBossRuneUpdateCells = new(PendingInteractionLimit);
    private readonly PendingQueue<InterPortalEvent> _pendingInterPortalEvents = new(PendingInteractionLimit);
    private int _primaryRemoteId;
}
