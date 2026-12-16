using System;
using Celeste.Mod.Core;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Monocle;
using MonoMod;
using MonoMod.Cil;
using MonoMod.Utils;

namespace Celeste {
    public class patch_Booster : Booster {

        private Sprite sprite;
        private bool red;

        public virtual MTexture ColorblindnessSymbol {
            get {
                if (!sprite.Visible || sprite.CurrentAnimationID is "" or "appear" or "pop")
                    return null;

                string kind = red ? "boosterRed" : "booster";
                return GFX.Game[$"everest/objects/{kind}/colorblindness_symbol"];
            }
        }

        public patch_Booster(Vector2 position, bool red)
            : base(position, red) {
            // no-op. MonoMod ignores this - we only need this to make the compiler shut up.
        }

        [MonoModIgnore]
        [PatchBoosterRender]
        public extern void Render();

        private void RenderColorblindness() {
            if (!CoreModule.Settings.ColorblindnessAccessibility || ColorblindnessSymbol is not MTexture tex)
                return;

            Vector2 position = Position + sprite.Position.Floor();
            tex.DrawCentered(position);
        }

    }
}

namespace MonoMod {
    /// <summary>
    /// Patch the booster rendering to add a symbol so colorblind players can discern red/green boosters.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchBoosterRender))]
    class PatchBoosterRenderAttribute : Attribute { }

    static partial class MonoModRules {

        public static void PatchBoosterRender(ILContext context, CustomAttribute attrib) {
            MethodDefinition m_RenderColorblindness = context.Method.DeclaringType.FindMethod("RenderColorblindness");

            ILCursor cursor = new ILCursor(context);
            cursor.GotoNext(MoveType.Before, instr => instr.MatchRet());

            cursor.EmitLdarg0();
            cursor.EmitCallvirt(m_RenderColorblindness);
        }

    }
}
