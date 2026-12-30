public sealed partial class NetNode
{
    /// <summary>Network-layer state for one remote player, separate from its in-world GhostKing.</summary>
    private sealed class RemotePlayerState
    {
        public int Id { get; }
        public double X;
        public double Y;
        public int Dir = 1;
        public bool HasPosition;
        public long LastPositionSequence;
        public long LastExitVoteSequence;
        public bool HasRemote;
        public string? LevelId;
        public string? RoomLevelId;
        public int? RoomId;
        public bool HasRoom;
        public int RidingShaft;
        public SeamlessCoop.PortableCore.HomunculusPose? Homunculus;
        public SeamlessCoop.Ghost.GhostBase.PetPose[]? Pets;
        public long LastPetSequence, PetsUntil;
        public string? Anim;
        public int? AnimQueue;
        public bool? AnimG;
        public bool HasAnim;
        public long AnimRevision;
        public int ConsecutiveAnims;
        public int Life;
        public int MaxLife;
        // Party HUD only. The body and rescue logic have their own room checks.
        public bool Downed;
        public int Lif;
        public int BonusLife;
        public int Recover;
        public string? Username;
        public bool Ready;
        public string? CoopId;
        public bool HasContinueSave;
        public string? Skin;
        public string? Head;
        public string HeadAnim = string.Empty;
        public bool HasHeadAnim;
        // Both slots can arrive before the same update, especially on a weapon swap.
        public readonly RemoteWeaponSnapshot?[] PendingWeapons = new RemoteWeaponSnapshot?[2];

        public RemotePlayerState(int id)
        {
            Id = id;
        }
    }
}
