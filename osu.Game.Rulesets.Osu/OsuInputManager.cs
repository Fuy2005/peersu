// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Input.Bindings;
using osu.Framework.Input.Events;
using osu.Framework.Lists;
using osu.Framework.Localisation;
using osu.Game.Input.Bindings;
using osu.Game.Localisation;
using osu.Game.Localisation.Osu;
using osu.Game.Rulesets.Osu.Objects.Drawables;
using osu.Game.Rulesets.Osu.UI;
using osu.Game.Rulesets.UI;
using osuTK;

namespace osu.Game.Rulesets.Osu
{
    public partial class OsuInputManager : RulesetInputManager<OsuAction>
    {
        public SlimReadOnlyListWrapper<OsuAction> PressedActions => KeyBindingContainer.PressedActions;

        /// <summary>
        /// Whether gameplay input buttons should be allowed.
        /// Defaults to <c>true</c>, generally used for mods like Relax which turn off main inputs.
        /// </summary>
        /// <remarks>
        /// Of note, auxiliary inputs like the "smoke" key are left usable.
        /// </remarks>
        public bool AllowGameplayInputs
        {
            get => ((OsuKeyBindingContainer)KeyBindingContainer).AllowGameplayInputs;
            set => ((OsuKeyBindingContainer)KeyBindingContainer).AllowGameplayInputs = value;
        }

        /// <summary>
        /// Whether the user's cursor movement events should be accepted.
        /// Can be used to block only movement while still accepting button input.
        /// </summary>
        public bool AllowUserCursorMovement { get; set; } = true;

        /// <summary>
        /// Whether the local user's tap actions (<see cref="OsuAction.LeftButton"/>, <see cref="OsuAction.RightButton"/>,
        /// <see cref="OsuAction.Smoke"/>) should be allowed. Peersu! closes this while the local player holds the Aim role,
        /// so only the Tap peer's remotely injected clicks hit circles. Programmatic injection via
        /// <c>KeyBindingContainer.TriggerPressed</c> is unaffected — it does not go through the binding table.
        /// </summary>
        /// <remarks>
        /// Setting this reloads the Realm-backed key binding store, so it must only be assigned from the update
        /// thread — never from a background disposal queue (see <c>CoopInputBridge.Dispose</c>).
        /// </remarks>
        public bool AllowUserTapInputs
        {
            get => ((OsuKeyBindingContainer)KeyBindingContainer).AllowUserTapInputs;
            set => ((OsuKeyBindingContainer)KeyBindingContainer).AllowUserTapInputs = value;
        }

        protected override KeyBindingContainer<OsuAction> CreateKeyBindingContainer(RulesetInfo ruleset, int variant, SimultaneousBindingMode unique)
            => new OsuKeyBindingContainer(ruleset, variant, unique);

        public bool CheckScreenSpaceActionPressJudgeable(Vector2 screenSpacePosition) =>
            // This is a very naive but simple approach.
            //
            // Based on user feedback of more nuanced scenarios (where touch doesn't behave as expected),
            // this can be expanded to a more complex implementation, but I'd still want to keep it as simple as we can.
            NonPositionalInputQueue.OfType<DrawableHitCircle.HitReceptor>().Any(c => c.CanBeHit() && c.ReceivePositionalInputAt(screenSpacePosition));

        public OsuInputManager(RulesetInfo ruleset)
            : base(ruleset, 0, SimultaneousBindingMode.Unique)
        {
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            Add(new OsuTouchInputMapper(this) { RelativeSizeAxes = Axes.Both });
        }

        protected override bool Handle(UIEvent e)
        {
            if ((e is MouseMoveEvent || e is TouchMoveEvent) && !AllowUserCursorMovement) return false;

            return base.Handle(e);
        }

        private partial class OsuKeyBindingContainer : RulesetKeyBindingContainer
        {
            private bool allowGameplayInputs = true;
            private bool allowUserTapInputs = true;

            /// <summary>
            /// Whether gameplay input buttons should be allowed.
            /// Defaults to <c>true</c>, generally used for mods like Relax which turn off main inputs.
            /// </summary>
            /// <remarks>
            /// Of note, auxiliary inputs like the "smoke" key are left usable.
            /// </remarks>
            public bool AllowGameplayInputs
            {
                get => allowGameplayInputs;
                set
                {
                    allowGameplayInputs = value;
                    ReloadMappings();
                }
            }

            /// <summary>
            /// Whether the local user's tap actions (<see cref="OsuAction.LeftButton"/>, <see cref="OsuAction.RightButton"/>,
            /// <see cref="OsuAction.Smoke"/>) should be allowed. When false, their bindings are filtered out of the
            /// mapping table, so raw keyboard/mouse events no longer produce those actions locally.
            /// </summary>
            public bool AllowUserTapInputs
            {
                get => allowUserTapInputs;
                set
                {
                    allowUserTapInputs = value;
                    ReloadMappings();
                }
            }

            public OsuKeyBindingContainer(RulesetInfo ruleset, int variant, SimultaneousBindingMode unique)
                : base(ruleset, variant, unique)
            {
            }

            protected override void ReloadMappings(IQueryable<RealmKeyBinding> realmKeyBindings)
            {
                base.ReloadMappings(realmKeyBindings);

                if (!AllowGameplayInputs)
                    KeyBindings = KeyBindings.Where(static b => b.GetAction<OsuAction>() == OsuAction.Smoke).ToList();

                if (!AllowUserTapInputs)
                    KeyBindings = KeyBindings.Where(static b =>
                    {
                        var action = b.GetAction<OsuAction>();
                        return action != OsuAction.LeftButton && action != OsuAction.RightButton && action != OsuAction.Smoke;
                    }).ToList();
            }
        }
    }

    public enum OsuAction
    {
        [LocalisableDescription(typeof(ActionStrings), nameof(ActionStrings.LeftButton))]
        LeftButton,

        [LocalisableDescription(typeof(ActionStrings), nameof(ActionStrings.RightButton))]
        RightButton,

        [LocalisableDescription(typeof(ActionStrings), nameof(ActionStrings.Smoke))]
        Smoke,

        [LocalisableDescription(typeof(OsuEditorStrings), nameof(OsuEditorStrings.HitCircleTool))]
        EditorHitCircleTool = 10000,

        [LocalisableDescription(typeof(OsuEditorStrings), nameof(OsuEditorStrings.SliderTool))]
        EditorSliderTool,

        [LocalisableDescription(typeof(OsuEditorStrings), nameof(OsuEditorStrings.SpinnerTool))]
        EditorSpinnerTool,

        [LocalisableDescription(typeof(OsuEditorStrings), nameof(OsuEditorStrings.GridFromPointsTool))]
        EditorGridFromPointsTool,

        [LocalisableDescription(typeof(OsuEditorStrings), nameof(OsuEditorStrings.ToggleGridSnap))]
        EditorToggleGridSnap,

        [LocalisableDescription(typeof(EditorStrings), nameof(EditorStrings.ToggleDistanceSnap))]
        EditorToggleDistanceSnap,
    }
}
