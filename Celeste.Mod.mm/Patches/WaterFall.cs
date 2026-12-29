using Microsoft.Xna.Framework;
using MonoMod;

namespace Celeste {
    class patch_WaterFall : WaterFall {
        public patch_WaterFall(EntityData data, Vector2 position) : base(data, position) { }

        [MonoModIgnore]
        [PatchWaterTopSurfaceNullCheck]
        public extern override void Update();
    }
}
