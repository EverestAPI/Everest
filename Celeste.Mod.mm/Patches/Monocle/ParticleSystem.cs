using Microsoft.Xna.Framework;
using MonoMod;
using System;
using System.Linq;
using MonoMod.Cil;
using Mono.Cecil;
using MonoMod.Utils;

namespace Monocle {
    public class patch_ParticleSystem : ParticleSystem {
        public patch_ParticleSystem(int depth, int maxParticles) : base(depth, maxParticles) {
            // no-op, ignored by MonoMod
        }

        [PatchParticleSystemGraphicalEmit] public void EmitGraphical(ParticleType type, int amount, Vector2 position, Vector2 positionRange) {}
        [PatchParticleSystemGraphicalEmit] public void EmitGraphical(ParticleType type, int amount, Vector2 position, Vector2 positionRange, float direction) {}
        [PatchParticleSystemGraphicalEmit] public void EmitGraphical(ParticleType type, int amount, Vector2 position, Vector2 positionRange, Color color) {}
        [PatchParticleSystemGraphicalEmit] public void EmitGraphical(ParticleType type, int amount, Vector2 position, Vector2 positionRange, Color color, float direction) {}
        [PatchParticleSystemGraphicalEmit] public void EmitGraphical(ParticleType type, Entity track, int amount, Vector2 position, Vector2 positionRange, float direction) {}
    }
}

namespace MonoMod {
    /// <summary>
    /// Copies the method body of the Emit method with the same signature, and replaces Calc.Random with Calc.GraphicsRandom.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchParticleSystemGraphicalEmit))]
    class PatchParticleSystemGraphicalEmitAttribute : Attribute {
    }

    static partial class MonoModRules {
        public static void PatchParticleSystemGraphicalEmit(ILContext context, CustomAttribute attrib) {
            FieldDefinition f_Calc_GraphicsRandom = context.Method.Module.GetType("Monocle.Calc").FindField("GraphicsRandom");

            var parameters = context.Method.Parameters;
            MethodDefinition m_Emit = context.Method.DeclaringType.Methods.Where(
                m => m.Name == "Emit"
                  && m.Parameters.Count == parameters.Count
                  && Enumerable.Zip(parameters, m.Parameters)
                               .All(tup => tup.First.ParameterType.FullName
                                        == tup.Second.ParameterType.FullName)
            ).First();

            context.Method.Body = m_Emit.Clone().Body;
            bool matched = false;
            foreach (var instr in context.Method.Body.Instructions) {
                if (instr.MatchLdsfld("Monocle.Calc", "Random")) {
                    instr.Operand = f_Calc_GraphicsRandom;
                    matched = true;
                }
            }
            if (!matched) throw new Exception("weh");
        }
    }
}
