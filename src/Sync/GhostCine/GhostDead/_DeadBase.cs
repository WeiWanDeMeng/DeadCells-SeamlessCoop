using dc.en;
using SeamlessCoop.Ghost.GhostBase;
 
namespace SeamlessCoop
{
    public static class _DeadBase
    {
        public static DeadBase deadBase = null!;
        public static Hero owen = null!;
        public static GhostKing? k = null;

        public static void EnterGhostDead(DeadBase @base, Hero hero, GhostKing? king)
        {
            deadBase = @base;
            owen = hero;
            k = king;

            @base.disableShowHUD = false;
            @base.cancellable = false;
        }
    }
}
