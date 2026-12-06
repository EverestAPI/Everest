#pragma warning disable CS0626 // Method, operator, or accessor is marked external and has no attributes on it

using System;
using Monocle;

namespace Celeste {
    /// <summary>
    /// Provides <see cref="BitTag"/> tags used by <see cref="Entity">Entities</see> throughout the game.
    /// </summary>
    public static class patch_Tags {

        // vanilla

        /// <summary>
        /// Tag used for Entities which should also update when the <see cref="Level"/> is frozen or paused (<see cref="Level.FrozenOrPaused"/>).
        /// </summary>
        public static BitTag PauseUpdate;

        /// <summary>
        /// Tag used for Entities which should also update when the <see cref="Level"/> is in a frozen state (<see cref="Level.Frozen"/>).
        /// </summary>
        /// <remarks>
        /// The frozen state is separate but similar to <see cref="Scene.Paused"/>, used for certain cutscenes, e.g. collecting all strawberry seeds, collecting a Heart Gem.<br/>
        /// Not to be confused with <see cref="Celeste.Freeze(System.Single)"/>, which freezes the entire section of the engine that updates the current scene.<br/>
        /// In order to have your entity update during those freezeframes, use <see cref="FreezeFrameUpdate"/>.
        /// </remarks>
        public static BitTag FrozenUpdate;

        /// <summary>
        /// Tag used for Entities which should also update during level transitions (<see cref="Level.Transitioning"/>).
        /// </summary>
        public static BitTag TransitionUpdate;

        /// <summary>
        /// Tag used for Entities to be rendered at HUD level.
        /// </summary>
        /// <remarks>
        /// This makes them use a 1920×1080 pixel space instead of 320×180 as in the <see cref="Level"/> scene.
        /// It is usually better to use <see cref="SubHUD"/>, since it interacts better with the pause menu.
        /// </remarks>
        public static BitTag HUD;

        /// <summary>
        /// Tag used for Entities which should not be unloaded during level transitions (<see cref="patch_Level.orig_TransitionRoutine"/>).
        /// </summary>
        /// <seealso cref="Global"/>
        public static BitTag Persistent;

        /// <summary>
        /// Tag used for Entities which should not be unloaded at all, either during level transitions (<see cref="patch_Level.orig_TransitionRoutine"/>) or when the entire level is unloaded (<see cref="Level.UnloadLevel"/>)
        /// </summary>
        /// <seealso cref="Persistent"/>
        public static BitTag Global;

        // everest

        /// <summary>
        /// Tag to be used for entities rendering like <see cref="SubHUD"/>, but using a 320×180 pixel space.
        /// </summary>
        public static BitTag PixelHUD;

        /// <summary>
        /// Tag to be used for entities rendering like <see cref="HUD"/>, but below the actual game HUD.
        /// </summary>
        public static BitTag SubHUD;

        /// <summary>
        /// Tag to be used for entities that should update during freeze frames.
        /// </summary>
        /// <remarks>
        /// If in a <see cref="Level"/>, <see cref="Tags.PauseUpdate"/> is also required for this entity to update during freeze frames when the level is <c>Paused</c>,
        /// <see cref="Tags.TransitionUpdate"/> is required to update during a transition, and <see cref="Tags.FrozenUpdate"/> is required to update when the level is <c>Frozen</c>.
        /// </remarks>
        public static BitTag FreezeFrameUpdate;

#pragma warning disable CS0612 // Class is obselete
#pragma warning disable CS0618 // Member is obselete
        public static extern void orig_Initialize();
        public static void Initialize() {
            orig_Initialize();
            TagsExt.SubHUD = SubHUD = new BitTag("subHUD");
            TagsExt.FreezeFrameUpdate = FreezeFrameUpdate = new BitTag("freezeFrameUpdate");
        }
#pragma warning restore CS0618
#pragma warning restore CS0612

    }

    [Obsolete]
    public static class TagsExt {

        /// <inheritdoc cref="patch_Tags.SubHUD"/>
        [Obsolete("Deprecated in favor of Tags.SubHUD")]
        public static BitTag SubHUD;

        /// <inheritdoc cref="patch_Tags.FreezeFrameUpdate"/>
        [Obsolete("Deprecated in favor of Tags.FreezeFrameUpdate")]
        public static BitTag FreezeFrameUpdate;

    }
}
