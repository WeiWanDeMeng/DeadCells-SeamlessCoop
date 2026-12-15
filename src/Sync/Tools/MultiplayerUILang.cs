using SeamlessCoop.Interface.ModuleInitializing;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Modules;
using ModCore.Utilities;
using Serilog;

namespace SeamlessCoop.Tools.ModLang
{
    public class MultiplayerModLang :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnGameEndInit
    {
        private WorldSync? Entry;
        public MultiplayerModLang(WorldSync entry)
        {
            Entry = entry;
            EventSystem.AddReceiver(this);
            GetText.Instance.RegisterMod("SeamlessCoopLang");
        }

        void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(WorldSync entry)
        {
            entry.Logger.Information("\x1b[32m[[WorldSync.MultiplayerModLang] Initializing MultiplayerModLang...]\x1b[0m ");
        }

        void IOnGameEndInit.OnGameEndInit()
        {
            var res = Entry!.Info.ModRoot!.GetFilePath("res.pak");
            FsPak.Instance.FileSystem.loadPak(res.AsHaxeString());
        }
    }
}