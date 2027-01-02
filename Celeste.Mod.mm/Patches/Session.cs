#pragma warning disable CS0626 // Method, operator, or accessor is marked external and has no attributes on it

using Celeste.Mod;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod;
using MonoMod.Cil;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Xml.Serialization;

namespace Celeste {
    public class patch_Session : Session {

        public class Slider {
            private patch_Session _Session;

            public string Name { get; init; }

            /// <summary>
            /// If this slider object has since been forgotten, using <see cref="patch_Session.ForgetSlider"/>.
            /// When this happens, the old slider object becomes more costly to use.
            /// </summary>
            public bool Forgotten { get; internal set; } = false;

            internal float _Value;

            internal Slider(patch_Session session, string name, float value = 0f) {
                _Session = session;
                Name = name;
                _Value = value;
            }

            // yes yes just avoiding a single ldfld+branch. whatever
            internal void _SetValueNotForgotten(float value) {
                float previous = _Value;
                _Value = value;
                Everest.Events.Session.SliderChanged(_Session, this, previous);
            }
            internal void _AddValueNotForgotten(float amount) => _SetValueNotForgotten(_Value + amount);

            /// <summary>
            /// Interact with the slider's value without necessarily needing a dictionary lookup.
            /// </summary>
            /// If the slider was <see cref="Forgotten"/> in the meantime, this still does a dictionary lookup.
            /// To avoid the performance cost of doing that many times, instead use <see cref="Get"/> / <see cref="Set"/>.
            public float Value {
                get {
                    if (Forgotten)
                        return _Session.GetSlider(Name);
                    return _Value;
                }
                set {
                    if (Forgotten)
                        _Session.SetSlider(Name, Value);
                    else _SetValueNotForgotten(value);
                }
            }

            /// <summary>
            /// Get the value of the slider, retrieving a new object if this one has been <see cref="Forgotten"/>.
            /// </summary>
            public static float Get(ref Slider self) {
                if (self.Forgotten)
                    self = self._Session.GetSliderObject(self.Name);
                return self._Value;
            }

            /// <summary>
            /// Set the value of the slider, retrieving a new object if this one has been <see cref="Forgotten"/>.
            /// </summary>
            public static void Set(ref Slider self, float value) {
                if (self.Forgotten)
                    self = self._Session.GetSliderObject(self.Name);
                self._SetValueNotForgotten(value);
            }

            /// <summary>
            /// Set the value of the slider, retrieving a new object if this one has been <see cref="Forgotten"/>.
            /// </summary>
            public static void Add(ref Slider self, float amount) {
                if (self.Forgotten)
                    self = self._Session.GetSliderObject(self.Name);
                self._AddValueNotForgotten(amount);
            }
        }

        /// <summary>
        /// Used internally for serialization.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static class SerializationOnly {
            [Serializable]
            [EditorBrowsable(EditorBrowsableState.Never)]
            public struct Slider {
                [XmlAttribute]
                public string Name;
                [XmlAttribute]
                public float Value;
            }
        }

        [XmlIgnore]
        private Dictionary<string, Slider> _Sliders;

        [XmlIgnore]
        public IReadOnlyDictionary<string, Slider> Sliders => _Sliders;

        /// <summary>
        /// Used internally for serialization; getting or setting this will cause issues.
        /// Instead, use <see cref="Sliders" />.
        /// </summary>
        ///
        /// NOTE: this cannot be private or [Obselete] because either of those would break serialization.
        [XmlArray("Sliders")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public SerializationOnly.Slider[] SlidersSerializationOnly {
            get {
                var result = new SerializationOnly.Slider[_Sliders.Count];
                int i = 0;
                foreach ((string name, Slider slider) in _Sliders) {
                    result[i++] = new() { Name = name, Value = slider._Value };
                }
                return result;
            }
            set {
                _Sliders.Clear();
                foreach (SerializationOnly.Slider slider in value) {
                    _Sliders[slider.Name] = new(this, slider.Name, slider.Value);
                }
            }
        }

        public bool RestartedFromGolden;

        public patch_Session(AreaKey area, string checkpoint = null, AreaStats oldStats = null) : base(area, checkpoint, oldStats) { }

        [MonoModReplace]
        [MonoModConstructor]
        private void ctor() {
            Audio = new();
            Flags = new();
            LevelFlags = new();
            Strawberries = new();
            DoNotLoad = new();
            Keys = new();
            Counters = new();
            SummitGems = new bool[6];
            FirstLevel = true;
            DarkRoomAlpha = 0.75f;

            JustStarted = true;
            InArea = true;
            _Sliders = new Dictionary<string, Slider>();
        }

        [PatchSessionOrigCtor]
        public extern void orig_ctor(AreaKey area, string checkpoint = null, AreaStats oldStats = null);

        [MonoModConstructor]
        public void ctor(AreaKey area, string checkpoint = null, AreaStats oldStats = null) {
            patch_AreaData areaData = patch_AreaData.Get(area);
            if (area.Mode == AreaMode.Normal) {
                areaData.RestoreASideAreaData();
            } else {
                areaData.OverrideASideMeta(area.Mode);
            }
            orig_ctor(area, checkpoint, oldStats);
        }

        public bool TryGetSliderObject(string slider, out Slider obj)
            => _Sliders.TryGetValue(slider, out obj);

        public Slider GetSliderObject(string slider) {
            if (TryGetSliderObject(slider, out Slider obj))
                return obj;

            _Sliders[slider] = obj = new(this, slider, 0f);
            Everest.Events.Session.SliderChanged(this, obj, null);
            return obj;
        }

        public float GetSlider(string slider)
            => TryGetSliderObject(slider, out Slider obj) ? obj._Value : 0f;

        public void SetSlider(string slider, float value)
            => GetSliderObject(slider)._SetValueNotForgotten(value);

        public void AddToSlider(string slider, float amount)
            => GetSliderObject(slider)._AddValueNotForgotten(amount);

        /// <summary>
        /// Unset a slider, forgetting that it exists.
        /// This may degrade performance for anyone holding the slider's <see cref="Slider"/> object; use sparingly!
        /// </summary>
        public void ForgetSlider(string slider) {
            if (!_Sliders.Remove(slider, out Slider forgotten))
                return;

            forgotten.Value = 0f;
            forgotten.Forgotten = true;
        }

    }
}

namespace Celeste.Mod {
    public static partial class Everest {
        public static partial class Events {
            public static class Session {
                /// <summary>
                /// Called whenever a <see cref="patch_Session.Slider"/>'s value changes'.
                /// </summary>
                public static event Action<patch_Session, patch_Session.Slider, float?> OnSliderChanged;
                internal static void SliderChanged(patch_Session session, patch_Session.Slider slider, float? previous)
                    => OnSliderChanged?.Invoke(session, slider, previous);
            }
        }
    }
}

namespace MonoMod {

    /// <summary>
    /// Patch the session .ctor to default to "" if the map has no rooms,
    /// or the default room does not exist
    /// </summary>
    [MonoModCustomMethodAttribute(nameof(MonoModRules.PatchSessionOrigCtor))]
    class PatchSessionOrigCtorAttribute : Attribute { }

    static partial class MonoModRules {
        public static void PatchSessionOrigCtor(ILContext context, CustomAttribute attrib) {
            ILCursor cursor = new ILCursor(context);
            cursor.GotoNext(MoveType.After, instr => instr.MatchCallvirt("Celeste.MapData", "StartLevel"));

            ILLabel end = cursor.DefineLabel();

            // go to ldfld string LevelData::Name if StartLevel() is not null
            ILLabel yesLdfldName = cursor.DefineLabel();
            cursor.Emit(OpCodes.Dup);
            cursor.Emit(OpCodes.Brtrue_S, yesLdfldName);

            // else replace it with null and skip the ldfld string LevelData::Name
            ILLabel noLdfldName = cursor.DefineLabel();
            cursor.Emit(OpCodes.Pop);
            cursor.Emit(OpCodes.Ldnull);
            cursor.Emit(OpCodes.Br_S, noLdfldName);

            // next opcode is ldfld string LevelData::Name; mark the labels
            cursor.MarkLabel(yesLdfldName);
            cursor.Index++;
            cursor.MarkLabel(noLdfldName);

            // now use the value if it's not null, else default to ""
            cursor.Emit(OpCodes.Dup);
            cursor.Emit(OpCodes.Brtrue_S, end);
            cursor.Emit(OpCodes.Pop);
            cursor.Emit(OpCodes.Ldstr, "");

            // don't forget to mark where the stfld string Session::Level is
            cursor.MarkLabel(end);
        }
    }
}
