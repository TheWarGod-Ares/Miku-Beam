using BepInEx;
using BlackMagicAPI.Managers;

namespace MikuBeam
{
    [BepInPlugin(Plugin.GUID, Plugin.NAME, Plugin.VERSION)]
    [BepInDependency("com.d1gq.black.magic.api")]
    [BepInDependency("com.magearena.modsync", BepInDependency.DependencyFlags.HardDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string GUID    = "com.thewargod_ares.mikubeam";
        public const string NAME    = "MikuBeam";
        public const string VERSION = "1.0.0";

        // ModSync: both host and client must have this mod installed
        public static string modsync = "all";
        private void Awake()
        {
            BlackMagicManager.RegisterSpell(this, typeof(MikuBeamData), typeof(MikuBeamLogic));
            Logger.LogInfo("Miku Beam loaded — say 'Miku Beam' to unleash chaos.");
        }
    }
}
