using SeamlessCoop;
using SeamlessCoop.Interface.ModuleInitializing;
using ModCore.Events;

namespace CineHookInitialize
{
    public class CineHooks : IEventReceiver, IOnAdvancedModuleInitializing
    {
        public CineHooks() => EventSystem.AddReceiver(this);

        void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(WorldSync entry)
        {
            entry.Logger.Information("\x1b[32m[[WorldSync.CineHooks] Initializing CineHooks...]\x1b[0m ");
        }
    }
}
