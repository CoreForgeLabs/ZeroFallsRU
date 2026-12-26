using System;
using System.Reflection;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace RuHook
{
    /// <summary>Global scaling for game screens whose UI was laid out in fixed 1080p pixels.</summary>
    public static class RuUi
    {
        static FieldInfo _uiScaleField;
        static bool _searched;
        // Fixed-screen layouts are built once from the startup value.  Pinning it avoids
        // mixing a startup layout with a later runtime slider value; HUD/tooltips still
        // follow CONFIG.uiScale directly, as before the patch.
        static float _pinnedScale;
        static bool _scalePinned;
        static bool _scaledBatchActive;
        static Effect _scaledViewportEffect;
        static Vector2 _scaledViewportOriginal;
        static bool _scaledViewportSaved;
        static SpriteBatch _lastBatch;
        static readonly Dictionary<SpriteBatch, BatchState> _batchStates = new Dictionary<SpriteBatch, BatchState>();
        static bool _widgetSplitActive;
        static bool _jumpDone;
        static DateTime _jumpSeenAt = DateTime.MinValue;
        static bool _actDone;
        static DateTime _actSeenAt = DateTime.MinValue;
        sealed class BatchState
        {
            public SpriteSortMode SortMode;
            public BlendState BlendState;
            public SamplerState SamplerState;
            public DepthStencilState DepthStencilState;
            public RasterizerState RasterizerState;
            public Effect Effect;
            public Matrix? Transform;
        }

        static void EnsureConfig()
        {
            if (_searched) return;
            _searched = true;
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = asm.GetType("CoOpSpRpG.CONFIG", false);
                    if (t == null) continue;
                    _uiScaleField = t.GetField("uiScale", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                    if (_uiScaleField != null) break;
                }
            }
            catch { }
        }

        static bool _overrideParsed;
        static float _overrideScale;

        /// <summary>
        /// Optional override for the fixed-screen scaling.
        /// ZF_UI_SCALE=0 / off / vanilla (or a ZF_UI_VANILLA.txt file next to WTF.exe) disables our
        /// scaling completely: patched screens then keep the game's original sizes and positions.
        /// ZF_UI_SCALE=1.25 (any number in (1..3]) uses that value for our scaling instead of
        /// CONFIG.uiScale.  HUD widgets keep following CONFIG.uiScale as before the patch.
        /// </summary>
        static float OverrideScale()
        {
            if (_overrideParsed) return _overrideScale;
            _overrideParsed = true;
            _overrideScale = 0f;
            try
            {
                string v = Environment.GetEnvironmentVariable("ZF_UI_SCALE");
                if (!string.IsNullOrEmpty(v))
                {
                    v = v.Trim().ToLowerInvariant();
                    if (v == "0" || v == "off" || v == "vanilla" || v == "no" || v == "false") { _overrideScale = 1f; return _overrideScale; }
                    float f;
                    if (float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f))
                    {
                        if (f > 1f && f <= 3f) { _overrideScale = f; return _overrideScale; }
                        if (f > 0f && f <= 1f) { _overrideScale = 1f; return _overrideScale; }
                    }
                }
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrEmpty(dir) && System.IO.File.Exists(System.IO.Path.Combine(dir, "ZF_UI_VANILLA.txt")))
                {
                    _overrideScale = 1f;
                }
            }
            catch { }
            return _overrideScale;
        }

        public static float Scale
        {
            get
            {
                EnsureConfig();
                try
                {
                    float over = OverrideScale();
                    if (over > 0f) return over;
                }
                catch { }
                try
                {
                    if (_uiScaleField != null)
                    {
                        if (!_scalePinned)
                        {
                            float v = Convert.ToSingle(_uiScaleField.GetValue(null));
                            _pinnedScale = (v > 1f && v <= 3f) ? v : 1f;
                            _scalePinned = true;
                        }
                        return _pinnedScale;
                    }
                }
                catch { }
                return 1f;
            }
        }

        public static int ScaleInt(int value)
        {
            float s = Scale;
            if (s <= 1f) return value;
            return (int)Math.Round(value / s);
        }

        public static float ScaleFloat(float value)
        {
            float s = Scale;
            if (s <= 1f) return value;
            return value / s;
        }

        /// <summary>Convert a physical mouse hotspot rectangle to logical UI pixels (hotspot only).</summary>
        public static void ScalePoint(ref Rectangle rect)
        {
            float s = Scale;
            if (s <= 1f) return;
            rect.X = (int)Math.Round(rect.X / s);
            rect.Y = (int)Math.Round(rect.Y / s);
        }

        /// <summary>Copy a physical hotspot into a separate logical rectangle, leaving the original intact.</summary>
        public static void CopyScaledRect(ref Rectangle source, out Rectangle dest)
        {
            dest = source;
            ScalePoint(ref dest);
        }

        public static float ScaleVector2(float value)
        {
            return ScaleFloat(value);
        }

        public static MouseState GetUiMouseState()
        {
#if TEST_RIG
            try { RuTest.Tick(); } catch { }
#endif
            MouseState m = Mouse.GetState();
            float s = Scale;
            if (s <= 1f) return m;
            return new MouseState(
                (int)Math.Round(m.X / s), (int)Math.Round(m.Y / s),
                m.ScrollWheelValue, m.LeftButton, m.MiddleButton, m.RightButton,
                m.XButton1, m.XButton2, m.HorizontalScrollWheelValue);
        }

        static bool _hudLogical;
        static string _lastScreenName;
        static bool _probeSearched;
        static FieldInfo _activeScreenField;
        static object _probeScreenObj;
        static bool _probeHudLogical;

        static bool IsLogicalScreen(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.Trim().ToLowerInvariant();
            if (n == "ship navigation" || n == "mp lobby" || n == "respawn" || n == "view" || n == "map" || n == "research") return true;
            if (n == "eva" || n == "eva navigation" || n == "engineering" || n == "logistics") return true;
            if (n.IndexOf("engineering", StringComparison.Ordinal) >= 0) return true;
            if (n.IndexOf("logistics", StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        /// <summary>Read the active screen name and keep _hudLogical correct even during a screen's Init.</summary>
        static bool HudLogicalNow()
        {
            try
            {
                if (!_probeSearched)
                {
                    _probeSearched = true;
                    foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type sm = asm.GetType("CoOpSpRpG.SCREEN_MANAGER", false);
                        if (sm == null) continue;
                        _activeScreenField = sm.GetField("ActiveScreen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        break;
                    }
                }
                if (_activeScreenField == null) return _hudLogical;
                object screen = _activeScreenField.GetValue(null);
                if (!ReferenceEquals(screen, _probeScreenObj))
                {
                    _probeScreenObj = screen;
                    string name = null;
                    if (screen != null)
                    {
                        PropertyInfo np = screen.GetType().GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
                        if (np != null) name = np.GetValue(screen, null) as string;
                    }
                    _probeHudLogical = IsLogicalScreen(name);
                }
                _hudLogical = _probeHudLogical;
            }
            catch { }
            return _hudLogical;
        }

        /// <summary>Viewport dimension for the HUD widgets whose layout is pinned to the screen edge.</summary>
        public static int HudDim(int value)
        {
            if (!HudLogicalNow()) return value;
            float s = Scale;
            if (s <= 1f) return value;
            return (int)Math.Round(value / s);
        }

        /// <summary>Convert the mouse position handed to a HUD widget when it is laid out in logical pixels.</summary>
        public static void HudRect(ref Rectangle rect)
        {
            if (!HudLogicalNow()) return;
            ScalePoint(ref rect);
        }

        /// <summary>Convert a draw position for UI batches drawn in logical pixels.</summary>
        public static Vector2 HudVector(Vector2 value)
        {
            if (!HudLogicalNow()) return value;
            float s = Scale;
            if (s <= 1f) return value;
            return new Vector2(value.X / s, value.Y / s);
        }

        public static MouseState GetHudMouseState()
        {
            if (!HudLogicalNow()) return Mouse.GetState();
            return GetUiMouseState();
        }

        /// <summary>The ship-status widget compensates its own position with CONFIG.uiScale; when it is
        /// rendered through a scaled batch its layout must not apply the scale a second time.</summary>
        public static float HudConfigScale()
        {
            return HudLogicalNow() ? 1f : Scale;
        }

        /// <summary>Tooltips are drawn unscaled and self-scaled with CONFIG.uiScale; a screen that
        /// works in logical mouse coordinates must hand the tooltip a physical position.</summary>
        public static Vector2 HudTooltipVector(Vector2 value)
        {
            if (!HudLogicalNow()) return value;
            float s = Scale;
            if (s <= 1f) return value;
            return new Vector2(value.X * s, value.Y * s);
        }

        /// <summary>The ship status widget is laid out in logical pixels but drawn by the scaled
        /// view batch, so it never applies CONFIG.uiScale a second time.</summary>
        public static float UnitScale()
        {
            return 1f;
        }

        /// <summary>CharacterInventory is an unscaled self-scaling overlay.  When a logical screen
        /// already draws the HUD widgets through its scaled batch, skip the duplicate copies.</summary>
        public static bool AllowInventoryHud(bool value)
        {
            return value && !HudLogicalNow();
        }

        /// <summary>Re-run the HUD widget edge layout when the active screen changes.  The widgets use
        /// logical pixels only while the interior screen draws them through a scaled batch; every other
        /// screen (and the shared world HUD) keeps the original physical layout.</summary>
        public static void RefreshScreen()
        {
            try
            {
                Type sm = null;
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    sm = asm.GetType("CoOpSpRpG.SCREEN_MANAGER", false);
                    if (sm != null) break;
                }
                if (sm == null) return;
                FieldInfo activeField = sm.GetField("ActiveScreen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object screen = activeField != null ? activeField.GetValue(null) : null;
                if (screen == null) return;
                PropertyInfo nameProp = screen.GetType().GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
                string name = nameProp != null ? nameProp.GetValue(screen, null) as string : null;
                if (name == null || name == _lastScreenName) return;
                _lastScreenName = name;
                _hudLogical = IsLogicalScreen(name);

                string[] widgets = { "questJournal", "widgetChat", "widgetParty", "widgetResources", "widgetInstance", "widgetSectorProgress", "widgetStatus", "widgetShip" };
                foreach (string fieldName in widgets)
                {
                    try
                    {
                        FieldInfo f = sm.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        object w = f != null ? f.GetValue(null) : null;
                        if (w == null) continue;
                        MethodInfo r = w.GetType().GetMethod("Resize", Type.EmptyTypes);
                        if (r != null) r.Invoke(w, null);
                    }
                    catch { }
                }
                try
                {
                    FieldInfo smf = screen.GetType().GetField("widgetStationMap", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    object w = smf != null ? smf.GetValue(screen) : null;
                    if (w != null)
                    {
                        MethodInfo r = w.GetType().GetMethod("Resize", Type.EmptyTypes);
                        if (r != null) r.Invoke(w, null);
                    }
                }
                catch { }
            }
            catch { }
        }

        /// <summary>Same call shape as SpriteBatch.Begin but applies the UI scale to the whole batch.</summary>
        public static void BeginScaled(SpriteBatch batch, SpriteSortMode sortMode, BlendState blendState,
            SamplerState samplerState, DepthStencilState depthStencilState, RasterizerState rasterizerState,
            Effect effect, Matrix? transformMatrix)
        {
            var state = Remember(batch, sortMode, blendState, samplerState, depthStencilState, rasterizerState, effect, transformMatrix);
            BeginWithState(batch, state, true);
        }

        static BatchState Remember(SpriteBatch batch, SpriteSortMode sortMode, BlendState blendState,
            SamplerState samplerState, DepthStencilState depthStencilState, RasterizerState rasterizerState,
            Effect effect, Matrix? transformMatrix)
        {
            ResetBatchTracking();
            var state = new BatchState { SortMode = sortMode, BlendState = blendState, SamplerState = samplerState,
                DepthStencilState = depthStencilState, RasterizerState = rasterizerState, Effect = effect, Transform = transformMatrix };
            _batchStates[batch] = state;
            _lastBatch = batch;
            return state;
        }

        /// <summary>Same call shape as SpriteBatch.Begin but leaves the batch unscaled; used by screens that
        /// scale individual sprites themselves. The arguments are remembered so a HUD sub-batch can be split off.</summary>
        public static void BeginObserved(SpriteBatch batch, SpriteSortMode sortMode, BlendState blendState,
            SamplerState samplerState, DepthStencilState depthStencilState, RasterizerState rasterizerState,
            Effect effect, Matrix? transformMatrix)
        {
            var state = Remember(batch, sortMode, blendState, samplerState, depthStencilState, rasterizerState, effect, transformMatrix);
            _scaledBatchActive = false;
            batch.Begin(sortMode, blendState, samplerState, depthStencilState, rasterizerState, effect, transformMatrix);
        }

        /// <summary>Same call shape as SpriteBatch.Begin, but a UI batch gets the nearest-neighbour
        /// sampler of <see cref="UiSampler"/>.  Used for the UI batches that magnify their own content by
        /// CONFIG.uiScale or that were skipped by the scaled-batch rules, so they no longer blur at a
        /// non-integer GUI scale.  ZF_UI_SAMPLER=linear restores the game's own filtering.</summary>
        public static void BeginCrisp(SpriteBatch batch, SpriteSortMode sortMode, BlendState blendState,
            SamplerState samplerState, DepthStencilState depthStencilState, RasterizerState rasterizerState,
            Effect effect, Matrix? transformMatrix)
        {
            batch.Begin(sortMode, blendState, UiSampler(samplerState), depthStencilState, rasterizerState, effect, transformMatrix);
        }

        static void BeginWithState(SpriteBatch batch, BatchState state, bool scaledState)
        {
            float s = Scale;
            bool scaled = scaledState && s > 1f;
            _scaledBatchActive = scaled;
            Matrix? m = state.Transform;
            bool scaledViewport = false;
            if (scaled && state.Effect != null)
            {
                try
                {
                    EffectParameter vp = state.Effect.Parameters["viewport"];
                    if (vp != null)
                    {
                        Vector2 original = vp.GetValueVector2();
                        vp.SetValue(original / s);
                        _scaledViewportEffect = state.Effect;
                        _scaledViewportOriginal = original;
                        _scaledViewportSaved = true;
                        scaledViewport = true;
                    }
                }
                catch { }
            }
            if (scaled && !scaledViewport)
            {
                Matrix scale = Matrix.CreateScale(s, s, 1f);
                m = state.Transform.HasValue ? Matrix.Multiply(state.Transform.Value, scale) : scale;
            }
            // A batch that is magnified through the spriteBasic "viewport" trick is scaled by the
            // shader, not by the matrix, but it is magnified all the same: its UI content must stay
            // crisp as well.  Only an unscaled batch keeps the sampler the game asked for.
            SamplerState sampler = (!scaled || (state.Effect != null && !scaledViewport))
                ? state.SamplerState
                : UiSampler(state.SamplerState);
            batch.Begin(state.SortMode, state.BlendState, sampler, state.DepthStencilState,
                state.RasterizerState, state.Effect, m);
        }

        /// <summary>Ends the current custom-scaled batch, then reopens it scaled for a block of HUD widgets.</summary>
        public static void SuspendWidgets()
        {
            if (_widgetSplitActive) return;
            SpriteBatch b = _lastBatch;
            BatchState state;
            if (b == null || !_batchStates.TryGetValue(b, out state)) return;
            _widgetSplitActive = true;
            _scaledBatchActive = false;
            b.End();
            RestoreScaledViewport();
            BeginWithState(b, state, true);
        }

        /// <summary>Closes the scaled widget batch and restores the original unscaled batch with the same arguments.</summary>
        public static void ResumeWidgets()
        {
            if (!_widgetSplitActive) return;
            _widgetSplitActive = false;
            SpriteBatch b = _lastBatch;
            BatchState state;
            if (b == null || !_batchStates.TryGetValue(b, out state)) return;
            _scaledBatchActive = false;
            b.End();
            RestoreScaledViewport();
            BeginWithState(b, state, false);
        }

        static void ResetBatchTracking()
        {
            _widgetSplitActive = false;
            _scaledBatchActive = false;
            RestoreScaledViewport();
        }

        static void RestoreScaledViewport()
        {
            if (!_scaledViewportSaved) return;
            try
            {
                _scaledViewportEffect.Parameters["viewport"].SetValue(_scaledViewportOriginal);
            }
            catch { }
            _scaledViewportSaved = false;
            _scaledViewportEffect = null;
        }

        static bool? _forceLinearSampler;

        /// <summary>Set ZF_UI_SAMPLER=linear to keep the game's own (blurry) filtering.</summary>
        static bool ForceLinearSampler()
        {
            if (_forceLinearSampler.HasValue) return _forceLinearSampler.Value;
            bool linear = false;
            try
            {
                string v = Environment.GetEnvironmentVariable("ZF_UI_SAMPLER");
                linear = !string.IsNullOrEmpty(v) && v.Trim().ToLowerInvariant().StartsWith("lin");
            }
            catch { }
            _forceLinearSampler = linear;
            return linear;
        }

        /// <summary>
        /// A UI batch that we scale up must not be magnified with a bilinear filter: at a
        /// non-integer GUI scale (the game default is 1.5) every glyph and panel edge gets
        /// resampled and the whole interface looks soft.  Nearest neighbour keeps the
        /// pixels sharp.  Wrapping samplers stay wrapping so scrolling backgrounds work.
        /// </summary>
        static SamplerState UiSampler(SamplerState requested)
        {
            if (ForceLinearSampler()) return requested;
            if (requested == null) return SamplerState.PointClamp;
            try
            {
                if (requested.Filter == TextureFilter.Point) return requested;
                bool wrap = ReferenceEquals(requested, SamplerState.LinearWrap) || ReferenceEquals(requested, SamplerState.AnisotropicWrap);
                return wrap ? SamplerState.PointWrap : SamplerState.PointClamp;
            }
            catch { return requested; }
        }

        /// <summary>Scroll-canvas scissor rectangles are in physical pixels, not transformed by SpriteBatch.</summary>
        public static Rectangle ScaleScissor(Rectangle r)
        {
            float s = Scale;
            if (!_scaledBatchActive || s <= 1f) return r;
            return new Rectangle((int)Math.Round(r.X * s), (int)Math.Round(r.Y * s),
                (int)Math.Round(r.Width * s), (int)Math.Round(r.Height * s));
        }

        /// <summary>Closes a batch and clears the scaled-batch marker used by scissor-aware widgets.</summary>
        public static void EndBatch(SpriteBatch batch)
        {
            _scaledBatchActive = false;
            _widgetSplitActive = false;
            batch.End();
            RestoreScaledViewport();
        }

        /// <summary>Closes the scaled UI batch and opens a normal unscaled batch (for the drawn cursor).</summary>
        public static void SeparateCursorBatch(SpriteBatch batch)
        {
            _scaledBatchActive = false;
            batch.End();
            RestoreScaledViewport();
            batch.Begin(SpriteSortMode.Immediate, BlendState.NonPremultiplied, SamplerState.PointClamp,
                DepthStencilState.None, RasterizerState.CullNone);
        }
    }
}
