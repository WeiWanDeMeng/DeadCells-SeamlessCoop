namespace SeamlessCoop.Interface.ModuleInitializing
{


    [ModCore.Events.Event(true)]
    public interface IOnAdvancedModuleInitializing
    {
        void OnAdvancedModuleInitializing(WorldSync entry);
    }

}

