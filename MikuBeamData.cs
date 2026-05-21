using BlackMagicAPI.Modules.Spells;
using UnityEngine;

namespace MikuBeam
{
    public class MikuBeamData : SpellData
    {
        public override string Name     => "Miku Beam";
        public override float  Cooldown => 90f;
        public override Color  GlowColor => new Color(0.25f, 0.75f, 1f); // bright cyan-blue

        // Extra voice-recognition triggers — Windows Speech Recognition doesn't know
        // the word "Miku" so we cover every plausible mis-hearing of it.
        public override string[] SubNames => new string[]
        {
            "Mica Beam",
            "Mika Beam",
            "Miko Beam",
            "Mickey Beam",
            "Meeko Beam",
            "Micro Beam",
            "Meeker Beam",
            "Miku",
            "Mica",
        };

        public override bool CanSpawnInTeamChest => false;

        // Set to true temporarily to force the spell into every chest while testing.
        public override bool DebugForceSpawn => false;
    }
}
