#pragma warning disable CS0626 // Method, operator, or accessor is marked external and has no attributes on it
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

using Celeste.Mod;
using Celeste.Mod.Core;
using Celeste.Mod.Entities;
using Celeste.Mod.Helpers;
using Celeste.Mod.Meta;
using Celeste.Mod.UI;
using FMOD.Studio;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Monocle;
using MonoMod;
using MonoMod.Cil;
using MonoMod.InlineRT;
using MonoMod.Utils;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

using _Level = Celeste.Level;
using _Player = Celeste.Player;

namespace Celeste {
    class patch_Level : Level {

        // We're effectively in GameLoader, but still need to "expose" private fields to our mod.
        private float flash;

        private Color flashColor = Color.White;

        private bool doFlash;

        private bool flashDrawPlayer;

        private static EventInstance PauseSnapshot;
        public static EventInstance _PauseSnapshot => PauseSnapshot;

        private static HashSet<string> _LoadStrings; // Generated in MonoModRules.PatchLevelLoader

        public SubHudRenderer SubHudRenderer;

        // we want to expose `ShouldCreateCassetteManager` to `CassetteListener` without modifying its visibility, so create an internal property that forwards to it
        [MonoModIgnore]
        private bool ShouldCreateCassetteManager { get; }
        internal bool _ShouldCreateCassetteManager => ShouldCreateCassetteManager;

        public class LoadOverride {

            public Player NextLoadedPlayer = null;
            public int SkipScreenWipes = 0;
            public bool ShouldAutoPause = false;

            public bool HasOverrides => NextLoadedPlayer != null || SkipScreenWipes != 0 || ShouldAutoPause;

        }

        private static readonly ConditionalWeakTable<Level, LoadOverride> LoadOverrides = new ConditionalWeakTable<Level, LoadOverride>();

        /// <summary>
        /// Registers an override of some level load parameters. Only one
        /// override can be registered for each level.
        /// </summary>
        /// <param name="level">The level for which to register the override</param>
        /// <param name="loadOverride">The override data to register</param>
        public static void RegisterLoadOverride(Level level, LoadOverride loadOverride) {
            if (loadOverride.HasOverrides)
                LoadOverrides.Add(level, loadOverride);
        }

        [Obsolete("Use RegisterLoadOverride instead")] public static Player NextLoadedPlayer;
        [Obsolete("Use RegisterLoadOverride instead")] public static int SkipScreenWipes;
        [Obsolete("Use RegisterLoadOverride instead")] public static bool ShouldAutoPause = false;

        public delegate Entity EntityLoader(Level level, LevelData levelData, Vector2 offset, EntityData entityData);
        public static readonly Dictionary<string, EntityLoader> EntityLoaders = new Dictionary<string, EntityLoader>();

        private float unpauseTimer;

        /// <summary>
        /// If in vanilla levels, gets the spawnpoint closest to the bottom left of the level.<br/>
        /// Otherwise, get the default spawnpoint from the level data if present, falling back to
        /// the first spawnpoint defined in the level data.
        /// </summary>
        public new Vector2 DefaultSpawnPoint {
            [MonoModReplace]
            get {
                if (Session.Area.GetLevelSet() == "Celeste")
                    return GetSpawnPoint(new Vector2(Bounds.Left, Bounds.Bottom));

                patch_LevelData levelData = (patch_LevelData) Session.LevelData;
                return levelData.DefaultSpawn ?? levelData.Spawns[0];
            }
        }

        [MonoModIgnore] // We don't want to change anything about the method...
        [PatchLevelCanPause] // ... except for manually manipulating the method via MonoModRules
        public extern bool get_CanPause();

        [MonoModIgnore] // We don't want to change anything about the method...
        [PatchLevelRender] // ... except for manually manipulating the method via MonoModRules
        public override extern void Render();

        [MonoModIgnore] // We don't want to change anything about the method...
        [PatchLevelUpdate] // ... except for manually manipulating the method via MonoModRules
        public extern new void Update();

        [MonoModIgnore] // don't put this in `Level` when we're done
        internal static extern void base_FreezeFrameUpdate(); // dummy method, will be replaced with the actual `base.FreezeFrameUpdate` call in the IL patch
        [PatchLevelFreezeFrameUpdate] // add the `virtual` flag to this method so it overrides the one in `patch_Scene` properly and calls `base.FreezeFrameUpdate`
        public void FreezeFrameUpdate() {
            Everest.Events.Level.BeforeFreezeFrameUpdate(this);

            // same logic as in `Level.Update` so entities with `TagsExt.FreezeFrameUpdate` and other "special update tags" are handled correctly
            if (FrozenOrPaused) {
                bool disabled = MInput.Disabled;
                MInput.Disabled = false;

                if (!Paused) {
                    foreach (Entity entity in base[Tags.FrozenUpdate]) {
                        if (entity.Active && entity.TagCheck(TagsExt.FreezeFrameUpdate)) {
                            entity.Update();
                        }
                    }
                }
                foreach (Entity entity in base[Tags.PauseUpdate]) {
                    if (entity.Active && entity.TagCheck(TagsExt.FreezeFrameUpdate)) {
                        entity.Update();
                    }
                }

                MInput.Disabled = disabled;
            } else if (!Transitioning) {
                if (RetryPlayerCorpse == null) {
                    base_FreezeFrameUpdate();
                } else {
                    foreach (Entity entity in base[Tags.PauseUpdate]) {
                        if (entity.Active && entity.TagCheck(TagsExt.FreezeFrameUpdate)) {
                            entity.Update();
                        }
                    }
                }
            } else {
                foreach (Entity entity in base[Tags.TransitionUpdate]) {
                    if (entity.TagCheck(TagsExt.FreezeFrameUpdate)) {
                        entity.Update();
                    }
                }
            }

            foreach (PostUpdateHook component in Tracker.GetComponents<PostUpdateHook>()) {
                if (component.Entity.Active && component.Entity.TagCheck(TagsExt.FreezeFrameUpdate)) {
                    component.OnPostUpdate();
                }
            }

            Everest.Events.Level.AfterFreezeFrameUpdate(this);
        }

        /// <summary>
        /// Flash the screen a solid color. Respects the user's advanced photosensitivity settings.
        /// </summary>
        /// <param name="color"></param>
        /// <param name="drawPlayerOver">Whether the player should render over the flash.</param>
        [MonoModReplace] // We copy the entirety of this method instead of doing an IL patch because it's 5 lines of code.
        public new void Flash(Color color, bool drawPlayerOver = false) {
            if (CoreModule.Settings.AllowScreenFlash) {
                doFlash = true;
                flashDrawPlayer = drawPlayerOver;
                flash = 1f;
                flashColor = color;
            }
        }

        [MonoModReplace]
        public new void RegisterAreaComplete() {
            bool completed = Completed;
            if (!completed) {
                Player player = base.Tracker.GetEntity<Player>();
                if (player != null) {
                    List<IStrawberry> strawbs = new List<IStrawberry>();
                    ReadOnlyCollection<Type> regBerries = StrawberryRegistry.GetBerryTypes();
                    foreach (Follower follower in player.Leader.Followers) {

                        if (regBerries.Contains(follower.Entity.GetType()) && follower.Entity is IStrawberry) {
                            strawbs.Add(follower.Entity as IStrawberry);
                        }
                    }
                    foreach (IStrawberry strawb in strawbs) {
                        strawb.OnCollect();
                    }
                }
                Completed = true;
                SaveData.Instance.RegisterCompletion(Session);
                Everest.Events.Level.Complete(this);
            }
        }

        /// <origdoc/>
        public extern void orig_DoScreenWipe(bool wipeIn, Action onComplete = null, bool hiresSnow = false);
        /// <summary>
        /// Activate the area-specific <see cref="ScreenWipe"/>.<br/>
        /// <seealso cref="AreaData.Wipe">See Also.</seealso><br/>
        /// If <see cref="SkipScreenWipes"/> is greater than zero, do nothing.
        /// </summary>
        /// <param name="wipeIn">Wipe direction.</param>
        /// <param name="onComplete"></param>
        /// <param name="hiresSnow"></param>
        public new void DoScreenWipe(bool wipeIn, Action onComplete = null, bool hiresSnow = false) {
            if (onComplete == null && !hiresSnow) {
                // Check if we should skip the screen wipe
#pragma warning disable 0618
                if (SkipScreenWipes > 0) {
                    SkipScreenWipes--;
                    return;
                }
#pragma warning restore 0618

                if (LoadOverrides.TryGetValue(this, out LoadOverride ovr) && ovr.SkipScreenWipes > 0) {
                    ovr.SkipScreenWipes--;
                    if (!ovr.HasOverrides)
                        LoadOverrides.Remove(this);
                    return;
                }
            }

            orig_DoScreenWipe(wipeIn, onComplete, hiresSnow);
        }

        // Needed for older mods.
        /// <inheritdoc cref="Level.NextColorGrade(string, float)"/>
        public void NextColorGrade(string next) {
            NextColorGrade(next, 1f);
        }

        /// <inheritdoc cref="Level.CompleteArea(bool, bool, bool)"/>
        public ScreenWipe CompleteArea(bool spotlightWipe = true, bool skipScreenWipe = false) {
            return CompleteArea(spotlightWipe, skipScreenWipe, false);
        }

        public extern void orig_Pause(int startIndex = 0, bool minimal = false, bool quickReset = false);
        public new void Pause(int startIndex = 0, bool minimal = false, bool quickReset = false) {
            orig_Pause(startIndex, minimal, quickReset);

            if (((patch_EntityList) (object) Entities).ToAdd.FirstOrDefault(e => e is TextMenu) is patch_TextMenu menu) {
                void Unpause() {
                    Everest.Events.Level.Unpause(this);
                }
                menu.OnPause += Unpause;
                menu.OnESC += Unpause;
                if (!quickReset) {
                    menu.OnCancel += Unpause; // the normal pause menu unpauses for all three of these, the quick reset menu does not
                    Everest.Events.Level.CreatePauseMenuButtons(this, menu, minimal);
                }
            }

            Everest.Events.Level.Pause(this, startIndex, minimal, quickReset);
        }

        /// <summary>
        /// Forcefully close the pause menu; resume from paused.
        /// </summary>
        public void Unpause() {
            if (Paused) {
                PauseMainMenuOpen = false;
                if (Entities.FindFirst<TextMenu>() is patch_TextMenu menu)
                    menu.CloseAndRun(Everest.SaveSettings(), null);
                Paused = false;
                Audio.Play("event:/ui/game/unpause");
                unpauseTimer = 0.15f;
            }
        }

        public extern void orig_TransitionTo(LevelData next, Vector2 direction);
        public new void TransitionTo(LevelData next, Vector2 direction) {
            orig_TransitionTo(next, direction);
            Everest.Events.Level.TransitionTo(this, next, direction);
        }

        [PatchTransitionRoutine]
        private extern IEnumerator orig_TransitionRoutine(LevelData next, Vector2 direction);
        private IEnumerator TransitionRoutine(LevelData next, Vector2 direction) {
            Player player = Tracker.GetEntity<Player>();
            if (player == null) {
                // Blame Rubydragon for performing a frame-perfect transition death during a speedrun :P -ade
                Engine.Scene = new LevelLoader(Session, Session.RespawnPoint);
                yield break;
            }

            IEnumerator orig = orig_TransitionRoutine(next, direction);

            // Don't perform any GBJ checks in vanilla maps.
            if (Session.Area.GetLevelSet() == "Celeste" || CoreModule.Settings.DisableAntiSoftlock) {
                while (orig.MoveNext())
                    yield return orig.Current;
                yield break;
            }

            player = Tracker.GetEntity<Player>();
            // No player? No problem!
            if (player == null) {
                while (orig.MoveNext())
                    yield return orig.Current;
                yield break;
            }

            Vector2 playerPos = player.Position;
            TimeSpan playerStuck = TimeSpan.FromTicks(Session.Time);

            while (orig.MoveNext()) {
                if (playerPos != player.Position)
                    playerStuck = TimeSpan.FromTicks(Session.Time);
                playerPos = player.Position;

                if ((TimeSpan.FromTicks(Session.Time) - playerStuck).TotalSeconds >= 5D) {
                    // Player stuck in GBJ - force-reload the level.
                    Session.Level = next.Name;
                    Session.RespawnPoint = Session.LevelData.Spawns.ClosestTo(player.Position);
                    Engine.Scene = new LevelLoader(Session, Session.RespawnPoint);
                    yield break;
                }

                yield return orig.Current;
            }
        }

        [PatchLevelLoader] // Manually manipulate the method via MonoModRules
        [PatchLevelLoaderDecalCreation]
        public extern void orig_LoadLevel(Player.IntroTypes playerIntro, bool isFromLoader = false);
        public new void LoadLevel(Player.IntroTypes playerIntro, bool isFromLoader = false) {
            // Read player introType from metadata as player enter the C-Side
            if (Session.FirstLevel && Session.StartedFromBeginning && Session.JustStarted
                && (!(Engine.Scene is LevelLoader loader) || !loader.PlayerIntroTypeOverride.HasValue)
                && Session.Area.Mode == AreaMode.CSide
                && (AreaData.GetMode(Session.Area) as patch_ModeProperties)?.MapMeta is MapMeta mapMeta && (mapMeta.OverrideASideMeta ?? false)
                && mapMeta.IntroType is Player.IntroTypes introType)
                playerIntro = introType;

            string mapName = Dialog.Has(mapName = AreaData.Get(Session.Area).Name) ? $" [{Dialog.Clean(mapName, Dialog.Languages["english"])}]" : null;
            if (Session.Area.Mode > 0)
                mapName = mapName + $" [{Session.Area.Mode}]";
            try {
                if (string.IsNullOrEmpty(Session.Level)) {
                    patch_LevelEnter.ErrorMessage = Dialog.Get("postcard_levelnorooms");
                    throw new NullReferenceException("Current map has no rooms.");
                }
                Logger.Verbose("LoadLevel", $"Loading room {Session.LevelData.Name} of '{Session.Area.GetSID()}{mapName}'");

                orig_LoadLevel(playerIntro, isFromLoader);

                // Check if we should auto-pause
#pragma warning disable 0618
                if (ShouldAutoPause) {
                    ShouldAutoPause = false;
                    Pause();
                }
#pragma warning restore 0618

                if (LoadOverrides.TryGetValue(this, out LoadOverride ovr) && ovr.ShouldAutoPause) {
                    ovr.ShouldAutoPause = false;
                    if (!ovr.HasOverrides)
                        LoadOverrides.Remove(this);

                    Pause();
                }

                if (Session.Area.GetLevelSet() != "Celeste") {
                    CameraUpwardMaxY = Camera.Y + 180f; // prevent badeline orb camera lock data persisting through screen transitions
                }
            } catch (Exception e) {
                if (patch_LevelEnter.ErrorMessage == null) {
                    if (e is ArgumentOutOfRangeException && e.MethodInStacktrace(typeof(Level), "get_DefaultSpawnPoint")) {
                        patch_LevelEnter.ErrorMessage = Dialog.Get("postcard_levelnospawn");
                    } else {
                        patch_LevelEnter.ErrorMessage = Dialog.Get("postcard_levelloadfailed").Replace("((sid))", Session.Area.GetSID());
                    }
                }

                Logger.Warn("LoadLevel", $"Failed loading room {Session.Level} of '{Session.Area.GetSID()}{mapName}'");
                Logger.LogDetailed(e);
                return;
            }
            Everest.Events.Level.LoadLevel(this, playerIntro, isFromLoader);
        }

        private AreaMode _PatchHeartGemBehavior(AreaMode levelMode) {
            if (Session.Area.GetLevelSet() == "Celeste") {
                // do not mess with vanilla.
                return levelMode;
            }

            MapMetaModeProperties properties = ((patch_MapData) Session.MapData).Meta;
            if (properties != null && (properties.HeartIsEnd ?? false)) {
                // heart ends the level: this is like B-Sides.
                // the heart will appear even if it was collected, to avoid a softlock if we save & quit after collecting it.
                return AreaMode.BSide;
            } else {
                // heart does not end the level: this is like A-Sides.
                // the heart will disappear after it is collected.
                return AreaMode.Normal;
            }
        }

        [ThreadStatic] private static Player _PlayerOverride;

        [Obsolete("Use LoadNewPlayerForLevel instead")] // Some mods hook this method ._.
        private static Player LoadNewPlayer(Vector2 position, PlayerSpriteMode spriteMode) {
            if (_PlayerOverride != null)
                return _PlayerOverride;

#pragma warning disable 0618
            Player player = NextLoadedPlayer;
            if (player != null) {
                NextLoadedPlayer = null;
                return player;
            }
#pragma warning restore 0618

            return new Player(position, spriteMode);
        }

        // Called from LoadLevel, patched via MonoModRules.PatchLevelLoader
        private static Player LoadNewPlayerForLevel(Vector2 position, PlayerSpriteMode spriteMode, Level lvl) {
            // Check if there is a player override (that isn't dead!)
            if (LoadOverrides.TryGetValue(lvl, out LoadOverride ovr) && ovr.NextLoadedPlayer is { Dead: false }) {
                Player player = ovr.NextLoadedPlayer;

                // Oh wait, you think we can just return the player override now?
                // Some mods might depend on the old method being called! ._.
                // (They might also depend on the exact semantics of NextLoadedPlayer holding the new player, but screw them in that case)
                // (Their fault for hooking into a private Everest-internal method)
#pragma warning disable 0618
                try {
                    _PlayerOverride = player;

                    Player actualPlayer = LoadNewPlayer(position, spriteMode);
                    if (actualPlayer != player)
                        return actualPlayer;
                } finally {
                    _PlayerOverride = null;
                }
#pragma warning restore 0618

                // The old method didn't object, actually apply the override now
                ovr.NextLoadedPlayer = null;

                if (!ovr.HasOverrides)
                    LoadOverrides.Remove(lvl);

                return player;
            }

            // Fall back to the obsolete overload
#pragma warning disable 0618
            return LoadNewPlayer(position, spriteMode);
#pragma warning restore 0618
        }

        internal EntityID CreateEntityId(LevelData levelData, EntityData entityData)
            => new EntityID(levelData.Name, entityData.ID + (_isLoadingTriggers ? 10000000 : 0));
        
        /// <summary>
        /// Search for a custom entity that matches the <see cref="EntityData.Name"/>.<br/>
        /// To register a custom entity, use <see cref="CustomEntityAttribute"/> or <see cref="Everest.Events.Level.OnLoadEntity"/>.<br/>
        /// <seealso href="https://github.com/EverestAPI/Resources/wiki/Custom-Entities-and-Triggers">Read More</seealso>.
        /// </summary>
        /// <param name="entityData"></param>
        /// <param name="level">The level to add the entity to.</param>
        /// <returns></returns>
        public static bool LoadCustomEntity(EntityData entityData, Level level) {
            LevelData levelData = level.Session.LevelData;
            Vector2 offset = new Vector2(levelData.Bounds.Left, levelData.Bounds.Top);

            var prevStoredData = _currentEntityData;
            
            // We don't get access to the entity if it got created by this event,
            // we'll let EntityList.Add set the entity data on the created entity.
            _currentEntityData = entityData;
            if (Everest.Events.Level.LoadEntity(level, levelData, offset, entityData))
                return true;
            
            // Now let's set this to null, as we have direct access to the entity and can set the entity data directly,
            // avoiding the possibility of unrelated entities getting their EntityData set due to being added in a ctor
            _currentEntityData = null;

            Entity loaded = null;

            if (EntityLoaders.TryGetValue(entityData.Name, out EntityLoader loader)) {
                loaded = loader(level, levelData, offset, entityData);
            }

            if (loaded == null) {
                // The following entities have hardcoded "attributes."
                // Everest allows custom maps to set them.
                switch (entityData.Name) {
                    case "everest/spaceController":
                        loaded = new SpaceController();
                        break;
                    case "spinner":
                        if (level.Session.Area.ID == 3 || (level.Session.Area.ID == 7 && level.Session.Level.StartsWith("d-")) || entityData.Bool("dust")) {
                            loaded = new DustStaticSpinner(entityData, offset);
                            break;
                        }

                        CrystalColor color;
                        switch (level.Session.Area.ID) {
                            case 5:
                                color = CrystalColor.Red;
                                break;
                            case 6:
                                color = CrystalColor.Purple;
                                break;
                            case 10:
                                color = CrystalColor.Rainbow;
                                break;
                            default: {
                                if ("core".Equals(entityData.Attr("color"), StringComparison.InvariantCultureIgnoreCase))
                                    color = (CrystalColor) (-1);
                                else if (!Enum.TryParse(entityData.Attr("color"), true, out color))
                                    color = CrystalColor.Blue;
                                break;
                            }
                        }

                        loaded = new CrystalStaticSpinner(entityData, offset, color);
                        break;
                    case "trackSpinner":
                        if (level.Session.Area.ID == 10 || entityData.Bool("star")) {
                            loaded = new StarTrackSpinner(entityData, offset);
                            break;
                        }
                        if (level.Session.Area.ID == 3 || (level.Session.Area.ID == 7 && level.Session.Level.StartsWith("d-")) || entityData.Bool("dust")) {
                            loaded = new DustTrackSpinner(entityData, offset);
                            break;
                        }

                        loaded = new BladeTrackSpinner(entityData, offset);
                        break;
                    case "rotateSpinner":
                        if (level.Session.Area.ID == 10 || entityData.Bool("star")) {
                            loaded = new StarRotateSpinner(entityData, offset);
                            break;
                        }
                        if (level.Session.Area.ID == 3 || (level.Session.Area.ID == 7 && level.Session.Level.StartsWith("d-")) || entityData.Bool("dust")) {
                            loaded = new DustRotateSpinner(entityData, offset);
                            break;
                        }

                        loaded = new BladeRotateSpinner(entityData, offset);
                        break;
                    case "checkpoint":
                        if (entityData.Position == Vector2.Zero && !entityData.Bool("allowOrigin")) {
                            // Workaround for mod levels with old versions of Ahorn containing a checkpoint at (0, 0):
                            // Create the checkpoint and avoid the start position update in orig_Load.
                            loaded = new Checkpoint(entityData, offset);
                        }
                        break;
                    case "cloud": {
                        patch_Cloud cloud = new Cloud(entityData, offset) as patch_Cloud;
                        if (entityData.Has("small"))
                            cloud.Small = entityData.Bool("small");
                        loaded = cloud;
                        break;
                    }
                    case "cobweb": {
                        patch_Cobweb cobweb = new Cobweb(entityData, offset) as patch_Cobweb;
                        if (entityData.Has("color"))
                            cobweb.OverrideColors = entityData.Attr("color")?.Split(',').Select(s => Calc.HexToColor(s)).ToArray();
                        loaded = cobweb;
                        break;
                    }
                    case "movingPlatform": {
                        patch_MovingPlatform platform = new MovingPlatform(entityData, offset) as patch_MovingPlatform;
                        if (entityData.Has("texture"))
                            platform.OverrideTexture = entityData.Attr("texture");
                        loaded = platform;
                        break;
                    }
                    case "sinkingPlatform": {
                        patch_SinkingPlatform platform = new SinkingPlatform(entityData, offset) as patch_SinkingPlatform;
                        if (entityData.Has("texture"))
                            platform.OverrideTexture = entityData.Attr("texture");
                        loaded = platform;
                        break;
                    }
                    case "crumbleBlock": {
                        patch_CrumblePlatform platform = new CrumblePlatform(entityData, offset) as patch_CrumblePlatform;
                        if (entityData.Has("texture"))
                            platform.OverrideTexture = entityData.Attr("texture");
                        loaded = platform;
                        break;
                    }
                    case "wire": {
                        Wire wire = new Wire(entityData, offset);
                        if (entityData.Has("color"))
                            wire.Color = entityData.HexColor("color");
                        loaded = wire;
                        break;
                    }
                }
            }
            
            if (loaded != null) {
                ((patch_Entity)loaded).SourceData ??= entityData;
                if (((patch_Entity)loaded).SourceId.Level is null)
                    ((patch_Entity)loaded).SourceId = ((patch_Level) level).CreateEntityId(levelData, entityData);
                
                level.Add(loaded);
            } else if (!_LoadStrings.Contains(entityData.Name)) {
                Logger.Warn("LoadLevel", $"Failed loading entity {entityData.Name}. Room: {entityData.Level.Name} Position: {entityData.Position}");
            }
            
            _currentEntityData = prevStoredData;
            return loaded != null;
        }

        private static object _GCCollectLock = Tuple.Create(new object(), "Level Transition GC.Collect");
        private static void _GCCollect() {
            if (!CoreModule.Settings.MultithreadedGC ?? false) {
                GC.Collect();
                return;
            }

            QueuedTaskHelperV2.Do(_GCCollectLock, () => {
                GC.Collect(1, GCCollectionMode.Forced, false);
            });
        }

        public extern Vector2 orig_GetFullCameraTargetAt(Player player, Vector2 at);
        public new Vector2 GetFullCameraTargetAt(Player player, Vector2 at) {
            Vector2 originalPosition = player.Position;
            player.Position = at;
            foreach (Entity trigger in Tracker.GetEntities<Trigger>()) {
                if (trigger is SmoothCameraOffsetTrigger smoothCameraOffset && player.CollideCheck(trigger)) {
                    smoothCameraOffset.OnStay(player);
                }
            }
            player.Position = originalPosition;

            return orig_GetFullCameraTargetAt(player, at);
        }

        public extern void orig_End();
        public override void End() {
            orig_End();

            Scene nextScene = patch_Engine.NextScene;

            // whether to reload the vanilla Portraits.xml when exiting.
            // if a map overrides the Portraits.xml and doesn't have portrait_madeline defined, the game would
            // crash when trying to load a save file (since it shows madeline's portrait)
            //
            // however we need to pay attention to the new scene, else we'll reload vanilla portraits too soon
            // and make custom portraits stop working. therefore, we ignore these scenes as they don't actually
            // exit the map
            bool shouldReloadPortraits = nextScene is not (LevelLoader or Pico8.CartridgeScene or OverworldReflectionsFall);

            // whether to break all links between this level and its entities.
            // similarly, if the scene we're entering shouldn't count as exiting the map, then ignore this.
            bool shouldDissociateEntities = nextScene is not (Pico8.CartridgeScene or OverworldReflectionsFall);

            Everest.Events.Level.End(this, nextScene, ref shouldReloadPortraits, ref shouldDissociateEntities);

            if (shouldReloadPortraits)
                GFX.PortraitsSpriteBank = new SpriteBank(GFX.Portraits, Path.Combine("Graphics", "Portraits.xml"));

            if (shouldDissociateEntities) {
                foreach (Entity entity in Entities)
                    ((patch_Entity) entity).DissociateFromScene();

                ((patch_EntityList) (object) Entities).ClearEntities();
            }
        }

        public Vector2 ScreenToWorld(Vector2 position) {
            Vector2 size = new Vector2(320f, 180f);
            Vector2 scaledSize = size / ZoomTarget;
            Vector2 offset = ZoomTarget != 1f ? (ZoomFocusPoint - scaledSize / 2f) / (size - scaledSize) * size : Vector2.Zero;
            float scale = Zoom * ((320f - ScreenPadding * 2f) / 320f);
            Vector2 paddingOffset = new Vector2(ScreenPadding, ScreenPadding * 9f / 16f);

            if (SaveData.Instance?.Assists.MirrorMode ?? false) {
                position.X = 1920f - position.X;
            }
            position /= 1920f / 320f;
            position -= paddingOffset;
            position = (position - offset) / scale + offset;
            position = Camera.ScreenToCamera(position);
            return position;
        }

        public Vector2 WorldToScreen(Vector2 position) {
            Vector2 size = new Vector2(320f, 180f);
            Vector2 scaledSize = size / ZoomTarget;
            Vector2 offset = ZoomTarget != 1f ? (ZoomFocusPoint - scaledSize / 2f) / (size - scaledSize) * size : Vector2.Zero;
            float scale = Zoom * ((320f - ScreenPadding * 2f) / 320f);
            Vector2 paddingOffset = new Vector2(ScreenPadding, ScreenPadding * 9f / 16f);

            position = Camera.CameraToScreen(position);
            position = (position - offset) * scale + offset;
            position += paddingOffset;
            position *= 1920f / 320f;
            if (SaveData.Instance?.Assists.MirrorMode ?? false) {
                position.X = 1920f - position.X;
            }
            return position;
        }

        private void FixChaserStatesTimeStamp() {
            if (Session.Area.GetLevelSet() != "Celeste" && unpauseTimer > 0f && Tracker.GetEntity<Player>()?.ChaserStates is { } chaserStates) {
                float offset = Engine.DeltaTime;

                // add one more frame at the end
                if (unpauseTimer - Engine.RawDeltaTime <= 0f)
                    offset *= 2;

                for (int i = 0; i < chaserStates.Count; i++) {
                    Player.ChaserState chaserState = chaserStates[i];
                    chaserState.TimeStamp += offset;
                    chaserStates[i] = chaserState;
                }
            }
        }

        private bool CheckForErrors() {
            bool errorPresent = patch_LevelEnter.ErrorMessage != null;
            if (errorPresent) {
                LevelEnter.Go(Session, false);
            }

            return errorPresent;
        }

        private bool _IsInDoNotLoadIncreased(LevelData level, EntityData entity) => Session.DoNotLoad.Contains(new EntityID(level.Name, entity.ID + 20000000));

        [ThreadStatic]
        internal static bool _isLoadingTriggers;
        
        [ThreadStatic]
        internal static EntityData _currentEntityData;

        [ThreadStatic]
        internal static EntityID _currentEntityId;
    }

    public static class LevelExt {

        internal static EventInstance PauseSnapshot => patch_Level._PauseSnapshot;

        [Obsolete("Use Level.SubHudRenderer instead.")]
        public static SubHudRenderer GetSubHudRenderer(this Level self)
            => ((patch_Level) self).SubHudRenderer;
        [Obsolete("Use Level.SubHudRenderer instead.")]
        public static void SetSubHudRenderer(this Level self, SubHudRenderer value)
            => ((patch_Level) self).SubHudRenderer = value;

    }
}

namespace Celeste.Mod {
    public static partial class Everest {
        public static partial class Events {
            public static partial class Level {
                public delegate void PauseHandler(_Level level, int startIndex, bool minimal, bool quickReset);
                /// <summary>
                /// Called after <see cref="_Level.Pause(int, bool, bool)"/>.
                /// </summary>
                public static event PauseHandler OnPause;
                internal static void Pause(_Level level, int startIndex, bool minimal, bool quickReset)
                    => OnPause?.Invoke(level, startIndex, minimal, quickReset);

                public delegate void UnpauseHandler(_Level level);
                /// <summary>
                /// Called after unpausing the Level.
                /// </summary>
                public static event UnpauseHandler OnUnpause;
                internal static void Unpause(_Level level) => OnUnpause?.Invoke(level);

                public delegate void CreatePauseMenuButtonsHandler(_Level level, patch_TextMenu menu, bool minimal);
                /// <summary>
                /// Called when the Level's pause menu is created.
                /// </summary>
                public static event CreatePauseMenuButtonsHandler OnCreatePauseMenuButtons;
                internal static void CreatePauseMenuButtons(_Level level, patch_TextMenu menu, bool minimal)
                    => OnCreatePauseMenuButtons?.Invoke(level, menu, minimal);

                public delegate void TransitionToHandler(_Level level, LevelData next, Vector2 direction);
                /// <summary>
                /// Called after <see cref="_Level.TransitionTo(LevelData, Vector2)"/>
                /// </summary>
                public static event TransitionToHandler OnTransitionTo;
                internal static void TransitionTo(_Level level, LevelData next, Vector2 direction)
                    => OnTransitionTo?.Invoke(level, next, direction);

                public delegate bool LoadEntityHandler(_Level level, LevelData levelData, Vector2 offset, EntityData entityData);
                /// <summary>
                /// Called during <see cref="patch_Level.LoadCustomEntity(EntityData, _Level)"/>.
                /// </summary>
                public static event LoadEntityHandler OnLoadEntity;
                internal static bool LoadEntity(_Level level, LevelData levelData, Vector2 offset, EntityData entityData) {
                    LoadEntityHandler onLoadEntity = OnLoadEntity;

                    if (onLoadEntity == null)
                        return false;

                    // replicates the InvokeWhileFalse extension method, but hardcoding the type to avoid dynamic dispatch
                    foreach (LoadEntityHandler handler in onLoadEntity.GetInvocationList()) {
                        if (handler(level, levelData, offset, entityData))
                            return true;
                    }

                    return false;
                }

                public delegate void LoadLevelHandler(_Level level, _Player.IntroTypes playerIntro, bool isFromLoader);
                /// <summary>
                /// Called after <see cref="_Level.LoadLevel"/>.<br/>
                /// This event is invoked <b>every time</b> a room is entered - transition, respawn, teleport, etc.
                /// </summary>
                /// <seealso cref="LevelLoader.OnLoadingThread"/>
                public static event LoadLevelHandler OnLoadLevel;
                internal static void LoadLevel(_Level level, _Player.IntroTypes playerIntro, bool isFromLoader)
                    => OnLoadLevel?.Invoke(level, playerIntro, isFromLoader);

                public delegate void CompleteHandler(_Level level);
                /// <summary>
                /// Called at the end of <see cref="_Level.RegisterAreaComplete"/>.
                /// </summary>
                public static event CompleteHandler OnComplete;
                internal static void Complete(_Level level)
                    => OnComplete?.Invoke(level);

                public delegate void EndHandler(_Level level, Scene nextScene, ref bool shouldReloadPortraits, ref bool shouldDissociateEntities);
                public static event EndHandler OnEnd;
                internal static void End(_Level level, Scene nextScene, ref bool shouldReloadPortraits, ref bool shouldDissociateEntities)
                    => OnEnd?.Invoke(level, nextScene, ref shouldReloadPortraits, ref shouldDissociateEntities);

                /// <summary>
                /// Called at the very beginning of <see cref="global::Celeste.Level.Update"/>.
                /// </summary>
                public static event Action<_Level> OnBeforeUpdate;
                internal static void BeforeUpdate(_Level level)
                    => OnBeforeUpdate?.Invoke(level);

                /// <summary>
                /// Called at the very end of <see cref="global::Celeste.Level.Update"/>.
                /// </summary>
                public static event Action<_Level> OnAfterUpdate;
                internal static void AfterUpdate(_Level level)
                    => OnAfterUpdate?.Invoke(level);
                
                /// <summary>
                /// Called at the very beginning of <see cref="patch_Level.FreezeFrameUpdate"/>.
                /// </summary>
                public static event Action<_Level> OnBeforeFreezeFrameUpdate;
                internal static void BeforeFreezeFrameUpdate(_Level level)
                    => OnBeforeFreezeFrameUpdate?.Invoke(level);
                
                /// <summary>
                /// Called at the very end of <see cref="patch_Level.FreezeFrameUpdate"/>.
                /// </summary>
                public static event Action<_Level> OnAfterFreezeFrameUpdate;
                internal static void AfterFreezeFrameUpdate(_Level level)
                    => OnAfterFreezeFrameUpdate?.Invoke(level);
            }
        }
    }
}

namespace MonoMod {
    /// <summary>
    /// Patch the Godzilla-sized level loading method instead of reimplementing it in Everest.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchLevelLoader))]
    class PatchLevelLoaderAttribute : Attribute { }

    /// <summary>
    /// Patch level loading method to copy decal rotation, color, and depth from <see cref="Celeste.DecalData" /> instances into newly created <see cref="Celeste.Decal" /> entities.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchLevelLoaderDecalCreation))]
    class PatchLevelLoaderDecalCreationAttribute : Attribute { }

    /// <summary>
    /// Patch the Godzilla-sized level updating method instead of reimplementing it in Everest.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchLevelUpdate))]
    class PatchLevelUpdateAttribute : Attribute { }
    
    /// <summary>
    /// Patch our <see cref="Celeste.patch_Level.FreezeFrameUpdate"/> to be marked as <c>virtual</c> so it overrides the base method, and to call the base method instead of the dummy.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchLevelFreezeFrameUpdate))]
    class PatchLevelFreezeFrameUpdateAttribute : Attribute { }

    /// <summary>
    /// Patch the Godzilla-sized level rendering method instead of reimplementing it in Everest.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchLevelRender))]
    class PatchLevelRenderAttribute : Attribute { }

    /// <summary>
    /// Patch the Godzilla-sized level transition method instead of reimplementing it in Everest.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchTransitionRoutine))]
    class PatchTransitionRoutineAttribute : Attribute { }

    /// <summary>
    /// A patch for the CanPause getter that skips the saving check.
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchLevelCanPause))]
    class PatchLevelCanPauseAttribute : Attribute { }

    static partial class MonoModRules {

        public static void PatchLevelLoader(ILContext context, CustomAttribute attrib) {
            FieldReference f_Session = context.Method.DeclaringType.FindField("Session");
            FieldReference f_Session_RestartedFromGolden = f_Session.FieldType.Resolve().FindField("RestartedFromGolden");
            MethodDefinition m_cctor = context.Method.DeclaringType.FindMethod(".cctor");
            MethodDefinition m_LoadNewPlayer = context.Method.DeclaringType.FindMethod("Celeste.Player LoadNewPlayerForLevel(Microsoft.Xna.Framework.Vector2,Celeste.PlayerSpriteMode,Celeste.Level)");
            MethodDefinition m_LoadCustomEntity = context.Method.DeclaringType.FindMethod("System.Boolean LoadCustomEntity(Celeste.EntityData,Celeste.Level)");
            MethodDefinition m_PatchHeartGemBehavior = context.Method.DeclaringType.FindMethod("Celeste.AreaMode _PatchHeartGemBehavior(Celeste.AreaMode)");

            // These are used for the static constructor patch
            FieldDefinition f_LoadStrings = context.Method.DeclaringType.FindField("_LoadStrings");
            TypeReference t_LoadStrings = f_LoadStrings.FieldType;
            MethodReference m_LoadStrings_Add = MonoModRule.Modder.Module.ImportReference(t_LoadStrings.Resolve().FindMethod("Add"));
            MethodReference m_LoadStrings_ctor = MonoModRule.Modder.Module.ImportReference(t_LoadStrings.Resolve().FindMethod("System.Void .ctor()"));
            m_LoadStrings_Add.DeclaringType = t_LoadStrings;
            m_LoadStrings_ctor.DeclaringType = t_LoadStrings;

            FieldReference f_isLoadingTriggers = context.Method.DeclaringType.FindField("_isLoadingTriggers")!;
            FieldReference f_currentEntityData = context.Method.DeclaringType.FindField("_currentEntityData")!;
            FieldReference f_currentEntityId = context.Method.DeclaringType.FindField("_currentEntityId")!;
            MethodReference m_IsInDoNotLoadIncreased = context.Method.DeclaringType.FindMethod("_IsInDoNotLoadIncreased")!;

            TypeDefinition t_GFX = MonoModRule.Modder.FindType("Celeste.GFX").Resolve();
            FieldDefinition f_GFX_SceneryTiles = t_GFX.FindField("SceneryTiles");

            MethodReference f_get_Transitioning = context.Method.DeclaringType.FindMethod("get_Transitioning");

            ILCursor cursor = new ILCursor(context);

            // Insert our custom entity loader and use it for levelData.Entities and levelData.Triggers
            //  Before: string name = entityData.Name;
            //  After:  string name = (!Level.LoadCustomEntity(entityData2, this)) ? entityData2.Name : "";
            int nameLoc = -1;
            for (int i = 0; i < 2; i++) {
                int idLoc = -1;

                Console.WriteLine("1");
                // Store the local used for the entityId for later use
                cursor.GotoNext(
                    instr => instr.MatchLdloc(out idLoc),
                    instr => instr.OpCode == OpCodes.Callvirt && (instr.Operand as MethodReference).GetID()
                        .Contains("HashSet`1<Celeste.EntityID>::Contains"));
                
                Console.WriteLine("2"); // There should only be two usages of Celeste.EntityData::Name
                cursor.GotoNext(
                    instr => instr.MatchLdfld("Celeste.EntityData", "Name"), // cursor.Next (get entity name)
                    instr => instr.MatchStloc(out nameLoc), // cursor.Next.Next (save entity name)
                    instr => instr.MatchLdloc(out _)
                    //instr => instr.MatchCall("<PrivateImplementationDetails>", "System.UInt32 ComputeStringHash(System.String)")
                    );
                
                // + _currentEntityData = entityData;
                // + _currentEntityId = entityId;
                cursor.Emit(OpCodes.Dup);
                cursor.EmitStsfld(f_currentEntityData);
                cursor.EmitLdloc(idLoc);
                cursor.EmitStsfld(f_currentEntityId);
                
                cursor.Emit(OpCodes.Dup);
                cursor.Emit(OpCodes.Ldarg_0);
                cursor.Emit(OpCodes.Call, m_LoadCustomEntity);
                cursor.Emit(OpCodes.Brfalse_S, cursor.Next); // False -> custom entity not loaded, so use the vanilla handler
                cursor.Emit(OpCodes.Pop);
                cursor.Emit(OpCodes.Ldstr, "");
                cursor.Emit(OpCodes.Br_S, cursor.Next.Next); // True -> custom entity loaded, so skip the vanilla handler by saving "" as the entity name
                cursor.Index++;

                if (i == 0) {
                    Console.WriteLine("3");
                    // Go to trigger processing next iteration
                    cursor.GotoNext(MoveType.After, instr => instr.MatchLdfld("Celeste.LevelData", "Triggers"));
                }
            }

            // Reset to apply trigger loading patches
            cursor.Index = 0;
            
            // + _currentEntityData = null;
            //   Celeste.ClutterBlockGenerator.Generate();
            Console.WriteLine("4");
            cursor.GotoNext(MoveType.AfterLabel, instr => instr.MatchCallOrCallvirt("Celeste.ClutterBlockGenerator", "Generate"));
            Instruction oldFinallyEnd = cursor.Next;
            cursor.Emit(OpCodes.Ldnull);
            Instruction newFinallyEnd = cursor.Prev;
            cursor.EmitStsfld(f_currentEntityData);
            foreach (ExceptionHandler handler in context.Body.ExceptionHandlers.Where(handler => handler.HandlerEnd == oldFinallyEnd)) {
                handler.HandlerEnd = newFinallyEnd;
                break;
            }
            
            int v_levelData = -1;
            Console.WriteLine("5");
            cursor.GotoNext(MoveType.Before, instr => instr.MatchLdloc(out v_levelData), instr => instr.MatchLdfld("Celeste.LevelData", "Triggers"));
            // set global flag _isLoadingTriggers to true
            cursor.EmitLdcI4(1);
            cursor.EmitStsfld(f_isLoadingTriggers);
            int v_entityData = -1;
            Console.WriteLine("6");
            cursor.GotoNext(instr => instr.MatchLdloc(out v_entityData), instr => instr.MatchLdfld("Celeste.EntityData", "ID"));
            ILLabel continueLabel = null;
            Console.WriteLine("7");
            cursor.GotoNext(MoveType.After, instr => instr.MatchBrtrue(out continueLabel));
            // add
            // || _IsInDoNotLoadIncreased(levelData, trigger)
            // to if condition for continue to handle triggers that already add 10000000 to their DoNotLoad entry
            cursor.EmitLdarg0();
            cursor.EmitLdloc(v_levelData);
            cursor.EmitLdloc(v_entityData);
            cursor.EmitCall(m_IsInDoNotLoadIncreased);
            cursor.EmitBrtrue(continueLabel);
            Console.WriteLine("8");
            cursor.GotoNext(MoveType.AfterLabel, instr => instr.MatchLdloc(out _), instr => instr.MatchLdfld("Celeste.LevelData", "FgDecals"));
            oldFinallyEnd = cursor.Next;
            
            // Clear _currentEntityData
            cursor.Emit(OpCodes.Ldnull);
            newFinallyEnd = cursor.Prev;
            cursor.EmitStsfld(f_currentEntityData);
            // set _isLoadingTriggers to false
            cursor.EmitLdcI4(0);
            cursor.EmitStsfld(f_isLoadingTriggers);
            // fix end of finally block
            foreach (ExceptionHandler handler in context.Body.ExceptionHandlers.Where(handler => handler.HandlerEnd == oldFinallyEnd)) {
                handler.HandlerEnd = newFinallyEnd;
                break;
            }

            // Reset to apply entity patches
            cursor.Index = 0;

            // Patch the winged golden berry so it counts golden deaths as a valid restart
            //  Before: if (this.Session.Dashes == 0 && this.Session.StartedFromBeginning)
            //  After:  if (this.Session.Dashes == 0 && (this.Session.StartedFromBeginning || this.Session.RestartedFromGolden))
            Console.WriteLine("9");
            cursor.GotoNext(instr => instr.MatchLdfld("Celeste.Session", "Dashes"));
            Console.WriteLine("10");
            cursor.GotoNext(MoveType.After, instr => instr.MatchLdfld("Celeste.Session", "StartedFromBeginning"));
            cursor.Emit(OpCodes.Brtrue_S, cursor.Next.Next); // turn this into an "or" by adding the strawberry immediately if the first condition is true
            cursor.Emit(OpCodes.Ldarg_0);
            cursor.Emit(OpCodes.Ldfld, f_Session);
            cursor.Emit(OpCodes.Ldfld, f_Session_RestartedFromGolden);

            // Patch the HeartGem handler to always load if HeartIsEnd is set in the map meta
            //  Before: if (!this.Session.HeartGem || this.Session.Area.Mode != AreaMode.Normal)
            //  After:  if (!this.Session.HeartGem || this._PatchHeartGemBehavior(this.Session.Area.Mode) != AreaMode.Normal)
            Console.WriteLine("11");
            cursor.GotoNext(
                instr => instr.MatchLdfld("Celeste.Level", "Session"),
                instr => instr.MatchLdflda("Celeste.Session", "Area"),
                instr => instr.MatchLdfld("Celeste.AreaKey", "Mode"),
                instr => instr.OpCode == OpCodes.Brfalse);
            cursor.Emit(OpCodes.Ldarg_0);
            cursor.Index += 3;
            cursor.Emit(OpCodes.Call, m_PatchHeartGemBehavior);

            // Patch Player creation so we avoid ever loading more than one at the same time
            //  Before: Player player = new Player(this.Session.RespawnPoint.Value, spriteMode);
            //  After:  Player player = Level.LoadNewPlayerForLevel(this.Session.RespawnPoint.Value, spriteMode, this);
            Console.WriteLine("12");
            cursor.GotoNext(instr => instr.MatchNewobj("Celeste.Player"));
            cursor.Emit(OpCodes.Ldarg_0);
            cursor.Next.OpCode = OpCodes.Call;
            cursor.Next.Operand = m_LoadNewPlayer;

            // Reset to apply patch for Scenery Tiles
            cursor.Index = 0;

            // Patch this bit of code to use GFX.SceneryTiles instead of creating the same tileset again
            //  before: Tileset tileset = new Tileset(GFX.Game["tilesets/scenery"], 8, 8);
            //  after:  Tileset tileset = GFX.SceneryTiles;
            Console.WriteLine("13");
            cursor.GotoNext(MoveType.AfterLabel,
                    instr => instr.MatchLdsfld("Celeste.GFX", "Game"),
                    instr => instr.MatchLdstr("tilesets/scenery")
                );
            // to remove:
            // - ldsfld Celeste.GFX::Game
            // - ldstr "tilesets/scenery"
            // - callvirt Monocle.Atlas::get_Item(string)
            // - ldc.i4.8
            // - ldc.i4.8
            // - newobj Monocle.Tileset::.ctor(class Monocle.MTexture, int32, int32)
            cursor.RemoveRange(6);
            cursor.Emit(OpCodes.Ldsfld, f_GFX_SceneryTiles);

            // Reset to apply static constructor patch
            cursor.Index = 0;

            // Patch the static constructor to populate the _LoadStrings hashset with every vanilla entity name
            // We use _LoadStrings in LoadCustomEntity to determine if an entity name is missing/invalid
            // We manually add "theoCrystalHoldingBarrier" first since its entity handler was removed (unused but still in 5A bin)
            string entityName = "theoCrystalHoldingBarrier";
            new ILContext(m_cctor).Invoke(il => {
                ILCursor cctorCursor = new ILCursor(il);

                cctorCursor.Emit(OpCodes.Newobj, m_LoadStrings_ctor);
                do {
                    cctorCursor.Emit(OpCodes.Dup);
                    cctorCursor.Emit(OpCodes.Ldstr, entityName);
                    cctorCursor.Emit(OpCodes.Callvirt, m_LoadStrings_Add);
                    cctorCursor.Emit(OpCodes.Pop); // HashSet.Add returns a bool.
                }
                while (cursor.TryGotoNext(
                    instr => instr.MatchLdloc(nameLoc), // We located this in our entity loader patch
                    instr => instr.MatchLdstr(out entityName))
                );
                cctorCursor.Emit(OpCodes.Stsfld, f_LoadStrings);
            });

            // Reset to apply other patches
            cursor.Index = 0;

            // Patch DelayAltMusic check
            //  before: if (!levelData.DelayAltMusic) { ... }
            //  after:  if (!levelData.DelayAltMusic || !Transitioning) { ... }
            ILLabel setAltMusicLabel = cursor.DefineLabel();

            Console.WriteLine("14");
            cursor.GotoNext(MoveType.After,
                    instr => instr.MatchLdfld("Celeste.LevelData", "DelayAltMusic")
                );
            cursor.EmitBrfalse(setAltMusicLabel);
            cursor.EmitLdarg0();
            cursor.EmitCallvirt(f_get_Transitioning);

            cursor.Index++; // after the brtrue
            cursor.MarkLabel(setAltMusicLabel);
        }

        public static void PatchLevelLoaderDecalCreation(ILContext context, CustomAttribute attrib) {
            TypeDefinition t_DecalData = MonoModRule.Modder.FindType("Celeste.DecalData").Resolve();
            TypeDefinition t_Decal = MonoModRule.Modder.FindType("Celeste.Decal").Resolve();

            FieldDefinition f_DecalData_Rotation = t_DecalData.FindField("Rotation");
            FieldDefinition f_DecalData_ColorHex = t_DecalData.FindField("ColorHex");
            FieldDefinition f_DecalData_Depth    = t_DecalData.FindField("Depth");

            FieldDefinition f_Decal_DepthSetByPlacement = t_Decal.FindField("DepthSetByPlacement");
            FieldDefinition f_Decal_ParallaxSetByPlacement = t_Decal.FindField("ParallaxSetByPlacement");

            MethodDefinition m_DecalData_HasDepth = t_DecalData.FindMethod("HasDepth");
            MethodDefinition m_DecalData_GetDepth = t_DecalData.FindMethod("GetDepth");

            MethodDefinition m_DecalData_HasParallax = t_DecalData.FindMethod("HasParallax");
            MethodDefinition m_DecalData_GetParallax = t_DecalData.FindMethod("GetParallax");

            MethodDefinition m_Decal_ctor         = t_Decal.FindMethod("System.Void .ctor(System.String,Microsoft.Xna.Framework.Vector2,Microsoft.Xna.Framework.Vector2,System.Int32,System.Single,System.String)");
            MethodDefinition m_Decal_MakeParallax = t_Decal.FindMethod("MakeParallax");

            ILCursor cursor = new ILCursor(context);

            int loc_decaldata = -1;
            int matches = 0;
            // move to just before each of the two Decal constructor calls (one for FGDecals and one for BGDecals), and obtain a reference to the DecalData local
            while (cursor.TryGotoNext(MoveType.After,
                                      instr => instr.MatchLdloc(out loc_decaldata),
                                      instr => instr.MatchLdfld("Celeste.DecalData", "Scale"),
                                      instr => instr.MatchLdcI4(Celeste.Depths.FGDecals)
                                            || instr.MatchLdcI4(Celeste.Depths.BGDecals))) {
                // load the depth from the DecalData, with the Celeste.Depths.??Decals value as a default
                cursor.Index--;
                cursor.Emit(OpCodes.Ldloc_S, (byte) loc_decaldata);
                cursor.Index++;
                cursor.Emit(OpCodes.Call, m_DecalData_GetDepth);

                // load the rotation and color from the DecalData
                cursor.Emit(OpCodes.Ldloc_S, (byte) loc_decaldata);
                cursor.Emit(OpCodes.Ldfld, f_DecalData_Rotation);
                cursor.Emit(OpCodes.Ldloc_S, (byte) loc_decaldata);
                cursor.Emit(OpCodes.Ldfld, f_DecalData_ColorHex);

                // and replace the Decal constructor to accept it
                cursor.Emit(OpCodes.Newobj, m_Decal_ctor);
                cursor.Remove();

                // if the depth was set in the DecalData (and therefore is already set on the Decal)...
                ILLabel after_set_depth = cursor.DefineLabel();
                cursor.Emit(OpCodes.Ldloc_S, (byte) loc_decaldata);
                cursor.Emit(OpCodes.Call, m_DecalData_HasDepth);
                cursor.Emit(OpCodes.Brfalse_S, after_set_depth);
                // store that information in the Decal
                cursor.Emit(OpCodes.Dup);
                cursor.Emit(OpCodes.Ldc_I4_1);
                cursor.Emit(OpCodes.Stfld, f_Decal_DepthSetByPlacement);
                cursor.MarkLabel(after_set_depth);

                // if the parallax was set in the DecalData (but not yet on the Decal)...
                ILLabel after_set_parallax = cursor.DefineLabel();
                cursor.Emit(OpCodes.Ldloc_S, (byte) loc_decaldata);
                cursor.Emit(OpCodes.Call, m_DecalData_HasParallax);
                cursor.Emit(OpCodes.Brfalse_S, after_set_parallax);
                // set the parallax...
                cursor.Emit(OpCodes.Dup);
                cursor.Emit(OpCodes.Ldloc_S, (byte) loc_decaldata);
                cursor.Emit(OpCodes.Call, m_DecalData_GetParallax);
                cursor.Emit(OpCodes.Call, m_Decal_MakeParallax);
                // ...and finally the fact that the parallax was set here
                cursor.Emit(OpCodes.Dup);
                cursor.Emit(OpCodes.Ldc_I4_1);
                cursor.Emit(OpCodes.Stfld, f_Decal_ParallaxSetByPlacement);
                cursor.MarkLabel(after_set_parallax);

                matches++;
            }
            if (matches != 2) {
                throw new Exception($"Too few matches for HasAttr(\"tag\"): {matches}");
            }
        }

        public static void PatchLevelUpdate(ILContext context, CustomAttribute attrib) {
            MethodDefinition m_FixChaserStatesTimeStamp = context.Method.DeclaringType.FindMethod("FixChaserStatesTimeStamp");
            MethodDefinition m_CheckForErrors = context.Method.DeclaringType.FindMethod("CheckForErrors");
            MethodReference m_Everest_CoreModule_Settings = MonoModRule.Modder.Module.GetType("Celeste.Mod.Core.CoreModule").FindProperty("Settings").GetMethod;
            TypeDefinition t_Everest_CoreModuleSettings = MonoModRule.Modder.Module.GetType("Celeste.Mod.Core.CoreModuleSettings");
            MethodReference m_ButtonBinding_Pressed = MonoModRule.Modder.Module.GetType("Celeste.Mod.ButtonBinding").FindProperty("Pressed").GetMethod;
            TypeDefinition t_Everest_Events_Level = MonoModRule.Modder.Module.GetType("Celeste.Mod.Everest/Events/Level");
            MethodReference m_Everest_Events_Level_BeforeUpdate = t_Everest_Events_Level.FindMethod(nameof(Everest.Events.Level.BeforeUpdate));
            MethodReference m_Everest_Events_Level_AfterUpdate = t_Everest_Events_Level.FindMethod(nameof(Everest.Events.Level.AfterUpdate));
            
            ILCursor cursor = new ILCursor(context);
            
            // Invoke Celeste.Mod.Everest.Events.Level.OnBeforeUpdate
            cursor.Emit(OpCodes.Ldarg_0).Emit(OpCodes.Call, m_Everest_Events_Level_BeforeUpdate);

            // Insert CheckForErrors() at the beginning so we can display an error screen if needed
            cursor.Emit(OpCodes.Ldarg_0).Emit(OpCodes.Call, m_CheckForErrors);
            // Insert an if statement that returns if we find an error at CheckForErrors
            ILLabel rest = cursor.DefineLabel();
            cursor.Emit(OpCodes.Brfalse, rest).Emit(OpCodes.Ret);

            // insert FixChaserStatesTimeStamp()
            cursor.MarkLabel(rest);
            cursor.MoveAfterLabels();
            cursor.Emit(OpCodes.Ldarg_0).Emit(OpCodes.Call, m_FixChaserStatesTimeStamp);

            /* We expect something similar enough to the following:
            call class Monocle.MInput/KeyboardData Monocle.MInput::get_Keyboard() // We're here
            ldc.i4.s 9
            callvirt instance bool Monocle.MInput/KeyboardData::Pressed(valuetype [FNA]Microsoft.Xna.Framework.Input.Keys)

            We're replacing
            MInput.Keyboard.Pressed(Keys.Tab)
            with
            CoreModule.Settings.DebugMap.Pressed
            */

            Console.WriteLine("15");
            cursor.GotoNext(instr => instr.MatchCall("Monocle.MInput", "get_Keyboard"),
                instr => instr.GetIntOrNull() == 9,
                instr => instr.MatchCallvirt("Monocle.MInput/KeyboardData", "Pressed"));
            // Remove the offending instructions, and replace them with property getter
            cursor.RemoveRange(3);
            cursor.Emit(OpCodes.Call, m_Everest_CoreModule_Settings);
            cursor.Emit(OpCodes.Call, t_Everest_CoreModuleSettings.FindProperty("DebugMap").GetMethod);
            cursor.Emit(OpCodes.Call, m_ButtonBinding_Pressed);
            
            // Invoke Everest.Events.Level.OnAfterUpdate before each ret.
            cursor.Index = 0;
            while (cursor.TryGotoNext(MoveType.AfterLabel, instr => instr.MatchRet())) {
                cursor.Emit(OpCodes.Ldarg_0).Emit(OpCodes.Call, m_Everest_Events_Level_AfterUpdate);
                cursor.Index++;
            }
        }

        public static void PatchLevelFreezeFrameUpdate(ILContext context, CustomAttribute attrib) {
            // mark the method as `virtual` so it registers as an override
            context.Method.IsVirtual = true;
            
            TypeDefinition t_Scene = context.Method.DeclaringType.BaseType.Resolve();
            MethodReference m_Scene_FreezeFrameUpdate = t_Scene.FindMethod("FreezeFrameUpdate");

            ILCursor cursor = new ILCursor(context);
            
            // replace the dummy method with the actual call to `base.FreezeFrameUpdate`
            cursor.GotoNext(MoveType.Before, instr => instr.MatchCall("Celeste.Level", "base_FreezeFrameUpdate"));
            cursor.Remove();
            cursor.EmitLdarg0();
            cursor.EmitCall(m_Scene_FreezeFrameUpdate);
        }

        public static void PatchLevelRender(ILContext context, CustomAttribute attrib) {
            FieldDefinition f_SubHudRenderer = context.Method.DeclaringType.FindField("SubHudRenderer");

            /* We expect something similar enough to the following:
            if (!this.Paused || !this.PauseMainMenuOpen || !Input.MenuJournal.Check || !this.AllowHudHide)
            {
                this.HudRenderer.Render(this);
            }
            and we want to prepend it with:
            this.SubHudRenderer.Render(this);
            */

            ILCursor cursor = new ILCursor(context);
            // Make use of the pre-existing Ldarg_0
            cursor.GotoNext(instr => instr.MatchLdfld("Monocle.Scene", "Paused"));
            // Retrieve a reference to Renderer.Render(Scene) from the following this.HudRenderer.Render(this)
            cursor.FindNext(out ILCursor[] render, instr => instr.MatchCallvirt("Monocle.Renderer", "Render"));
            MethodReference m_Renderer_Render = (MethodReference) render[0].Next.Operand;

            cursor.Emit(OpCodes.Ldfld, f_SubHudRenderer);
            cursor.Emit(OpCodes.Ldarg_0);
            cursor.Emit(OpCodes.Callvirt, m_Renderer_Render);
            // Re-add the Ldarg_0 we cannibalized
            cursor.Emit(OpCodes.Ldarg_0);
        }

        public static void PatchTransitionRoutine(MethodDefinition method, CustomAttribute attrib) {
            MethodDefinition m_GCCollect = method.DeclaringType.FindMethod("System.Void _GCCollect()");

            // The level transition routine is stored in a compiler-generated method.
            method = method.GetEnumeratorMoveNext();

            new ILContext(method).Invoke(il => {
                ILCursor cursor = new ILCursor(il);
                cursor.GotoNext(instr => instr.MatchCall("System.GC", "Collect"));
                // Replace the method call.
                cursor.Next.Operand = m_GCCollect;
            });
        }

        public static void PatchLevelCanPause(ILContext il, CustomAttribute attrib) {
            ILCursor c = new ILCursor(il);
            c.GotoNext(MoveType.After, instr => instr.MatchCall("Celeste.UserIO", "get_Saving"));
            c.Emit(OpCodes.Pop);
            c.Emit(OpCodes.Ldc_I4_0);
        }

    }
}
