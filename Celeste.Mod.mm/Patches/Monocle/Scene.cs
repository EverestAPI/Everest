using Celeste;
using Celeste.Mod.Registry;
using Mono.Cecil;
using Monocle;
using MonoMod;
using MonoMod.Cil;
using MonoMod.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Monocle {
    class patch_Scene : Scene {
        public event Action OnStartOfFrame;

#pragma warning disable CS0414
        [MonoModIgnore]
    	public new event Action OnEndOfFrame;
#pragma warning restore CS0414

        [MonoModReplace]
        public new bool OnInterval(float interval) {
            return (int) (((double) TimeActive - Engine.DeltaTime) / interval) < (int) ((double) TimeActive / interval);
        }

        [MonoModReplace]
        public new bool OnInterval(float interval, float offset) {
            return Math.Floor(((double) TimeActive - offset - Engine.DeltaTime) / interval) < Math.Floor(((double) TimeActive - offset) / interval);
        }
        
        /// <summary>
        /// Finds all entities created from an EntityData with the specified SID, using the Tracker if possible.
        /// </summary>
        public IEnumerable<Entity> FindEntitiesWithSid(string sid) {
            var types = EntityRegistry.GetKnownTypesFromSid(sid);
            switch (types.Count)
            {
                case 0:
                    return Enumerable.Empty<Entity>();
                case 1:
                    return ((patch_Tracker)Tracker).GetEntitiesTrackIfNeeded(types.First());
                default:
                    return types.SelectMany(x => ((patch_Tracker)Tracker).GetEntitiesTrackIfNeeded(x));
            }
        }

        internal void ClearOnStartOfFrame() => OnStartOfFrame = null;
        internal void ClearOnEndOfFrame() => OnEndOfFrame = null;

        [MonoModIgnore]
        [PatchSceneBeforeUpdate]
        public extern void BeforeUpdate();

        private void InvokeOnStartOfFrame()
            => Interlocked.Exchange(ref OnStartOfFrame, null)?.Invoke();

        [MonoModReplace]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public new virtual void AfterUpdate() {
            Interlocked.Exchange(ref OnEndOfFrame, null)?.Invoke();
        }

        /// <summary>
        /// Called during freeze frames instead of the normal <see cref="Scene.Update"/>.
        /// </summary>
        public virtual void FreezeFrameUpdate() {
            if (!Paused) {
                foreach (patch_Entity entity in this[TagsExt.FreezeFrameUpdate]) {
                    if (entity.Active) {
                        entity.Update();
                    }
                }
            }
        }
    }
}

namespace MonoMod {
    /// <summary>
    /// Patch <see cref="patch_Scene.BeforeUpdate"/> to invoke <see cref="patch_Scene.OnStartOfFrame"/>.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchSceneBeforeUpdate))]
    class PatchSceneBeforeUpdateAttribute : Attribute { }

    public static partial class MonoModRules {
        public static void PatchSceneBeforeUpdate(ILContext il, CustomAttribute attrib) {
            MethodDefinition m_Scene_InvokeOnStartOfFrame = il.Method.DeclaringType.FindMethod("InvokeOnStartOfFrame")!;

            ILCursor cursor = new(il);

            // invoke `OnStartOfFrame` at the very end of the method
            // ```diff
            //   ...
            //   Entities.UpdateLists();
            //   TagLists.UpdateLists();
            //   RendererList.UpdateLists();
            // + InvokeOnStartOfFrame();
            // ```
            cursor.GotoNext(MoveType.Before, instr => instr.MatchRet());
            cursor.EmitLdarg0();
            cursor.EmitCall(m_Scene_InvokeOnStartOfFrame);
        }
    }
}
