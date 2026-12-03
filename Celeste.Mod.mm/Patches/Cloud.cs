using System;
using Celeste.Mod.Core;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Monocle;
using MonoMod;
using MonoMod.Cil;
using MonoMod.Utils;

namespace Celeste {
    class patch_Cloud : Cloud {

        public static ParticleType P_FragilePassive;

        public bool? Small;
        private bool fragile;

        public virtual ParticleType ColorblindnessParticleType => fragile ? P_FragilePassive : null;

        public patch_Cloud(Vector2 position, bool fragile)
            : base(position, fragile) {
            // no-op. MonoMod ignores this - we only need this to make the compiler shut up.
        }

        [MonoModIgnore] // We don't want to change anything about the method...
        [PatchCloudAdded] // ... except for manually manipulating the method via MonoModRules
        public extern new void Added(Scene scene);

        public bool IsSmall(bool value) => Small ?? value;

        [MonoModIgnore] // We don't want to change anything about the method...
        [PatchCloudUpdate] // ... except for manually manipulating the method via MonoModRules
        public extern new void Update();

        private void UpdateColorblindness() {
            if (!CoreModule.Settings.ColorblindnessAccessibility || !Scene.OnInterval(0.06f) || ColorblindnessParticleType is not ParticleType particleType)
                return;

            Calc.PushRandom((Scene.TimeActive, Position).GetHashCode());

            (Scene as Level).ParticlesBG.Emit(
                type: particleType,
                amount: 1,
                position: Position + new Vector2(0f, 6f),
                positionRange: new Vector2(Collider.Width * 0.4f, 3f)
            );

            Calc.PopRandom();
        }

    }
}

namespace MonoMod {
    /// <summary>
    /// Patch the Cloud.Added method instead of reimplementing it in Everest.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchCloudAdded))]
    class PatchCloudAddedAttribute : Attribute { }

    /// <summary>
    /// Patch the Cloud.Update method to add particles so colourblind players can discern fragile clouds.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchCloudUpdate))]
    class PatchCloudUpdateAttribute : Attribute { }

    static partial class MonoModRules {

        public static void PatchCloudAdded(ILContext context, CustomAttribute attrib) {
            MethodDefinition m_IsSmall = context.Method.DeclaringType.FindMethod("System.Boolean Celeste.Cloud::IsSmall(System.Boolean)");

            ILCursor cursor = new ILCursor(context);

            cursor.GotoNext(instr => instr.MatchCall(out MethodReference m) && m.Name == "SceneAs");
            // Push `this`, to be used later by `IsSmall`
            cursor.Emit(OpCodes.Ldarg_0);

            /* We expect something similar enough to the following:
            ldfld    Celeste.AreaMode Celeste.AreaKey::Mode
            brfalse.s    // We're here
            */
            // We want to be BEFORE !=
            cursor.GotoNext(MoveType.After, instr => instr.MatchLdfld("Celeste.AreaKey", "Mode") &&
                instr.Next.OpCode == OpCodes.Brfalse_S);

            // Process.
            cursor.Emit(OpCodes.Call, m_IsSmall);
        }

        public static void PatchCloudUpdate(ILContext context, CustomAttribute attrib) {
            MethodDefinition m_UpdateColorblindness = context.Method.DeclaringType.FindMethod("UpdateColorblindness");

            ILCursor cursor = new ILCursor(context);

            cursor.GotoNext(instr => instr.MatchLdfld("Celeste.Cloud", "respawnTimer"));
            cursor.GotoNext(MoveType.After,
                            instr => instr.MatchRet());
            cursor.MoveAfterLabels();

            cursor.EmitLdarg0();
            cursor.EmitCall(m_UpdateColorblindness);
        }

    }
}
