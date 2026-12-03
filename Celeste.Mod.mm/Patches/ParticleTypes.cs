#pragma warning disable CS0626 // Method, operator, or accessor is marked external and has no attributes on it

using Celeste.Mod;
using Monocle;
using System;

namespace Celeste {
    static class patch_ParticleTypes {

        public static extern void orig_Load();
        public static void Load() {
            orig_Load();

            patch_Cloud.P_FragilePassive = new ParticleType {
                SourceChooser = ParticleTypes.Dust.SourceChooser,
                Size = 0.6f,
                ScaleOut = true,
                ColorMode = ParticleType.ColorModes.Choose,
                Color = Cloud.P_FragileCloud.Color,
                Color2 = Calc.HexToColor("f8c3dd"),
                Direction = MathF.PI / 2f,
                DirectionRange = MathF.PI / 10f,
                RotationMode = ParticleType.RotationModes.Random,
                LifeMin = 0.6f,
                LifeMax = 1.4f,
                SpeedMin = 10f,
                SpeedMax = 20f,
                SpeedMultiplier = 0.15f
            };

            Everest.Events.ParticleTypes.Load();
        }

    }
}

namespace Celeste.Mod {
    public static partial class Everest {
        public static partial class Events {
            public static class ParticleTypes {
                /// <summary>
                /// Called when particle types are loaded.
                /// If particle types have already been loaded, and you add another subscription, it will be called immediately.
                /// </summary>
                public static event Action OnLoad {
                    add {
                        onLoad += value;
                        if (GFX.Loaded) value();
                    }
                    remove {onLoad -= value;}
                }
                private static event Action onLoad;
                internal static void Load()
                    => onLoad?.Invoke();
            }
        }
    }
}
