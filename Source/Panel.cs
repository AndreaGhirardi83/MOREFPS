// In-game panel of the mod: opens from the "MF" button of Unified UI (or from the on-screen MF button if UUI is missing)
// or with Ctrl+Shift+J. All settings change live, without going through the ESC menu.
using System;
using System.Collections.Generic;
using System.Reflection;
using ColossalFramework.UI;
using UnityEngine;

namespace MoreFPS
{
    public static class Panel
    {
        public static bool IsOpen;
        public static float WindowWidth { get { return 430f * S; } }   // [revision 15] for the on-screen statistics
        public static bool LayoutActive;
        const float S = 1.4f;                 // interface scale (everything 40% larger)
        static Rect window = new Rect(-1, 110, 430 * S, 640 * S);
        static Vector2 scroll;
        static bool wasOpen;
        static GUIStyle stWindow, stTitle, stText, stSmall, stButton, stCheckbox, stSlider, stThumb, stClose;
        static Texture2D background, titleBackground;
        static bool occlusionSection = true, legendSection = true;

        // ---------------------------------------------------------------- "MF" icon on black (40x40)
        const string ICON_B64 = "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAAElUlEQVR4XtVZv0srWRQ+E2OIYjBikWAhWAkrKdMoglpso5VgsWzhgGAkClr7B2ghFioKisVbUV4nosHiqSsIdoJFtBO0M/G3BiXGmFm+szl5k3EmGdk1+j643Jmb6znf/e4958yMCv2Ekr3U0A8PD3sdDodD9/uHIZPJZKampu6yDvJ4yA16JhYKhdRUKvVHIpEIaJrmNPzR/w32qShK2uPxRF0u1/f5+flvOp8aiDHJrq6uWp/PtxKLxX4/Pj6meDxOmqZx+0goisLN5/NRU1MT+f3+H/F4/M9IJHLNfnt6esqIyKGq6lYwGASbFBGliShT4gafKXAAF3DKciPq7+/v7ezsBLlnRVE0tOyWl6zX+X0GF3CCgA5N05RUKtUbjUZBBmp++LaaQXeUysAFnMDNEQ6HvYlE4reLiwucRRD+yCNXEFnfDnABJ3BzuN1uEHN+JjEjslyc4CZ57vNkswZzKkki/i+QRPwGyE16WB0B4zyzIDObY7Gtb2BJ0O6ZtDPPzhwrmBJ0Op3k8XhyhqHA3d2/pVLvDOMo15gLiFIPDw/0+vrKY3pbVmpj/PHxkVIp1Ih85BHERBBobm6mtbU1FHG+Lysro4mJCRofH2eH6XSax0BicnKSent7c2NAa2sroVwCYgt2YF9sCnCPRY6MjNDKygpf62GqYHl5OdXU1ORNHBoaopmZGV4pyMGw3++nvr4+qqqqyjfq/GnWzJYZqqurTcdNCcpDAkiADBSrq6uj7u5uWlpaYhWfn59JVVUmh9+xctlC/TEQW1Abto6Ojujy8jJHRsZPT09NA6xgFMMpDIgTqLi8vEwvLy/kdrtRw3O/YY7V46McHfSjo6MUiURM1TKecaBgHpTg2NjY4OtgMEjt7e1MBmo2NDSwkdXVVSb9EShIEKisrKSFhYXctgwMDDDBcDjM/cnJCW87FC0EUXdsbIx2dna4bW9vc7++vk5er9f+GdRHWEVFBUWjUVYpFApRW1sbBwbUhKogd3Z2ltseq6Qs44FAwJSIy+UyHS+qIICgmJ2d5eva2lqam5tjg8hbi4uLrLJdJBIJurq6ouvra+7RsEDJm0ZYBoleRSRiqLi/v895TYJmc3OTYrEYNTY2FuUHAtjmwcFBDhIJQAmg+/v792+xQFII8mBLSwurB8PT09O26qweqDK3t7dFF5TzbWempBoc5oODA17t1tYW7e3tsZpW22MGHBcsTnp5abKCZaKGUyRqQBJvMpnkMoaIfXp6ytkUklLOjIkatmSLpdTZfWO0LHXI+miA9NhqkEST4JFe5ujnAyh1elu4fw9MCaIU7e7u5hRE5AFYvT6NiMI3Nzc8XxTEOROILZRDbOv5+XnerhRDHkHZmsPDQ+ro6Hjzt8bnOrlHhJvNB6xsyeKKwVRB48EtZqzQfONvds+eoODTjF0UcvpeQkbYSjOfiV+GYP4r3NcAc3Ikk0m8IKftvBqWClkuaeaGDzSqqv5dX1+PsgGiJfuiZfyClvWdBhdw4o9HGHS5XH8FAgFIyu+Kn6GmzucruIATE/7qHzC//CfgX+IjuuBL/hviH2PxTTF/maTDAAAAAElFTkSuQmCC";
        static Texture2D icon;
        public static Texture2D Icon()
        {
            if (icon != null) return icon;
            icon = new Texture2D(40, 40, TextureFormat.RGBA32, false);
            try { icon.LoadImage(Convert.FromBase64String(ICON_B64)); }
            catch (Exception) { }
            icon.name = "MoreFPS_MF";
            icon.filterMode = FilterMode.Bilinear;
            return icon;
        }

        // ---------------------------------------------------------------- Unified UI (via reflection, no dependency)
        static UIComponent uuiButton;
        public static bool UuiPresent;

        static int uuiAttempts;
        static float nextUuiAttempt;

        public static void RegisterUui()
        {
            if (uuiButton != null) return;
            UuiPresent = false;
            try
            {
                Assembly lib = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.GetName().Name != "UnifiedUILib") continue;
                    if (lib == null || a.GetName().Version > lib.GetName().Version) lib = a;
                }
                if (lib == null) return;
                Type api = lib.GetType("UnifiedUI.API.UUIAPI");
                if (api == null) return;
                MethodInfo reg = null;
                foreach (MethodInfo m in api.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name != "Register") continue;
                    ParameterInfo[] p = m.GetParameters();
                    if (p.Length == 8 && p[3].ParameterType == typeof(Texture2D) && p[4].ParameterType == typeof(Action<bool>)) { reg = m; break; }
                }
                if (reg == null) return;
                Action<bool> onClick = v => { IsOpen = v; };
                object r = reg.Invoke(null, new object[] { "MoreFPS_MF", null, "More FPS", Icon(), onClick, null, null, null });
                uuiButton = r as UIComponent;
                UuiPresent = uuiButton != null;
            }
            catch (Exception e) { Debug.Log("[More FPS] Unified UI not available: " + e.Message); UuiPresent = false; }
        }

        public static void ReleaseUui()
        {
            try { if (uuiButton != null) UnityEngine.Object.Destroy(uuiButton.gameObject); } catch (Exception) { }
            uuiButton = null;
            UuiPresent = false;
            IsOpen = false;
            uuiAttempts = 0;
            HideShield();
        }

        static void SyncUui()
        {
            if (uuiButton == null) return;
            try
            {
                PropertyInfo p = uuiButton.GetType().GetProperty("IsActive");
                if (p != null && (bool)p.GetValue(uuiButton, null) != IsOpen) p.SetValue(uuiButton, IsOpen, null);
            }
            catch (Exception) { }
        }

        public static void Toggle()
        {
            IsOpen = !IsOpen;
            SyncUui();
        }

        // ---------------------------------------------------------------- "shield": blocks the game clicks under the panel
        static UIPanel shield;

        static void UpdateShield(bool mouseOver)
        {
            try
            {
                if (shield == null)
                {
                    UIView v = UIView.GetAView();
                    if (v == null) return;
                    shield = (UIPanel)v.AddUIComponent(typeof(UIPanel));
                    shield.name = "MoreFPS_Shield";
                    shield.isInteractive = true;
                    shield.backgroundSprite = "";
                    shield.relativePosition = Vector3.zero;
                    shield.isVisible = false;
                }
                if (mouseOver)
                {
                    shield.size = shield.GetUIView().GetScreenResolution();
                    shield.relativePosition = Vector3.zero;
                    if (!shield.isVisible) { shield.isVisible = true; shield.BringToFront(); }
                }
                else if (shield.isVisible) shield.isVisible = false;
            }
            catch (Exception) { }
        }

        static void HideShield()
        {
            try { if (shield != null) shield.isVisible = false; } catch (Exception) { }
        }

        public static void DestroyPanel()
        {
            ReleaseUui();
            try { if (shield != null) UnityEngine.Object.Destroy(shield.gameObject); } catch (Exception) { }
            shield = null;
        }

        // called by Update
        public static void Refresh()
        {
            Vector2 m = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            bool mouseOver = IsOpen && window.Contains(m);
            if (!UuiPresent && Settings.ButtonMF && ButtonRect().Contains(m)) mouseOver = true;
            UpdateShield(mouseOver);
            // Unified UI may not be ready yet when the city finishes loading: retry for a few seconds
            if (!UuiPresent && uuiAttempts < 10 && Time.realtimeSinceStartup >= nextUuiAttempt)
            {
                uuiAttempts++;
                nextUuiAttempt = Time.realtimeSinceStartup + 2f;
                RegisterUui();
            }
            // [revision 39] closed in any way (key, x, MF button, Unified UI): one write, if something changed
            if (wasOpen && !IsOpen) Settings.SaveIfChanged();
            wasOpen = IsOpen;
        }

        static Rect ButtonRect() { return new Rect(Screen.width - 20 - 40 * S, 70, 40 * S, 40 * S); }

        // ---------------------------------------------------------------- drawing (called by OnGUI)
        static int Px(float v) { return Mathf.RoundToInt(v * S); }

        static void BuildStyles()
        {
            if (stWindow != null) return;
            background = new Texture2D(1, 1); background.SetPixel(0, 0, new Color(0.08f, 0.08f, 0.09f, 0.94f)); background.Apply();
            titleBackground = new Texture2D(1, 1); titleBackground.SetPixel(0, 0, new Color(0.2f, 0.2f, 0.22f, 1f)); titleBackground.Apply();
            stWindow = new GUIStyle(GUI.skin.window);
            stWindow.normal.background = background; stWindow.onNormal.background = background;
            stWindow.normal.textColor = Color.white; stWindow.onNormal.textColor = Color.white;
            stWindow.padding = new RectOffset(Px(10), Px(10), Px(26), Px(10));
            stWindow.fontStyle = FontStyle.Bold; stWindow.fontSize = Px(13);
            stTitle = new GUIStyle(GUI.skin.label); stTitle.fontStyle = FontStyle.Bold; stTitle.normal.textColor = new Color(1f, 0.85f, 0.3f);
            stTitle.fontSize = Px(13);
            stTitle.normal.background = titleBackground; stTitle.padding = new RectOffset(Px(6), Px(6), Px(3), Px(3)); stTitle.margin = new RectOffset(0, 0, Px(8), Px(4));
            stText = new GUIStyle(GUI.skin.label); stText.normal.textColor = new Color(0.92f, 0.92f, 0.92f); stText.wordWrap = true;
            stText.fontSize = Px(13);
            stSmall = new GUIStyle(stText); stSmall.fontSize = Px(11); stSmall.normal.textColor = new Color(0.75f, 0.75f, 0.75f);
            stButton = new GUIStyle(GUI.skin.button); stButton.fontSize = Px(13);
            stButton.padding = new RectOffset(Px(6), Px(6), Px(4), Px(4)); stButton.margin = new RectOffset(Px(3), Px(3), Px(3), Px(3));
            stClose = new GUIStyle(stButton); stClose.padding = new RectOffset(0, 0, 0, 0); stClose.margin = new RectOffset(0, 0, 0, 0);
            // checkbox drawn as text: Unity's one cannot be enlarged without distorting
            stCheckbox = new GUIStyle(stText); stCheckbox.wordWrap = true;
            stCheckbox.hover.textColor = new Color(1f, 0.95f, 0.6f);
            stCheckbox.padding = new RectOffset(Px(2), Px(2), Px(2), Px(2));
            stSlider = new GUIStyle(GUI.skin.horizontalSlider); stSlider.fixedHeight = Px(12);
            stThumb = new GUIStyle(GUI.skin.horizontalSliderThumb); stThumb.fixedWidth = Px(10); stThumb.fixedHeight = Px(12);
        }

        public static void Draw(Action startAB, bool abRunning)
        {
            BuildStyles();
            if (!UuiPresent && Settings.ButtonMF)
            {
                Rect rp = ButtonRect();
                if (GUI.Button(rp, GUIContent.none, GUIStyle.none)) Toggle();
                GUI.DrawTexture(rp, Icon(), ScaleMode.ScaleToFit);
            }
            // the window uses GUILayout: it is drawn only when the layout pass is active (at most one
            // frame of delay after opening it from the button)
            if (!IsOpen || !LayoutActive) return;
            if (window.x < 0) window.x = Screen.width - window.width - 20;
            window.width = 430 * S;
            window.height = Mathf.Min(760f * S, Screen.height - window.y - 40f);
            GUI.color = Color.white;
            window = GUI.Window(0x4D46, window, w => DrawContents(startAB, abRunning), "More FPS " + ModVersion.Number + "  -  Ctrl+Shift+J", stWindow);
            window.x = Mathf.Clamp(window.x, 0, Screen.width - 60);
            window.y = Mathf.Clamp(window.y, 0, Screen.height - 60);
        }

        static void Mark() { Settings.MarkChanged(); }

        static bool Checkbox(bool v, string text)
        {
            bool n = GUILayout.Button((v ? "[X]  " : "[   ]  ") + text, stCheckbox) ? !v : v;
            if (n != v) Mark();
            return n;
        }

        static float Slider(float v, float min, float max, float step, string text, string unit)
        {
            GUILayout.Label(text + ":  " + v.ToString(step >= 1f ? "0" : "0.##") + unit, stText);
            float n = GUILayout.HorizontalSlider(v, min, max, stSlider, stThumb);
            if (step > 0f) n = Mathf.Round(n / step) * step;
            n = Mathf.Clamp(n, min, max);
            if (Math.Abs(n - v) > 1e-5f) Mark();
            GUILayout.Space(Px(6));
            return n;
        }

        static void DrawContents(Action startAB, bool abRunning)
        {
            if (GUI.Button(new Rect(window.width - Px(28), Px(4), Px(22), Px(19)), "x", stClose)) { IsOpen = false; SyncUui(); }
            scroll = GUILayout.BeginScrollView(scroll);
            // [revision 15] two modes. Normal: clean, toggles and sliders. Statistics: in addition the test commands
            // and the advanced options; the detailed numbers are on screen, in sections (not repeated here)
            bool statsOn = Settings.Statistics;

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Settings.TestAB ? (Settings.EnabledBeforeTest ? "Culling after test: ON" : "Culling after test: off") : Settings.Enabled ? (Occlusion.CullPaused ? "Culling: ON (paused here)" : "Culling: ON") : "Culling: off", stButton)) { if (Settings.TestAB) Settings.EnabledBeforeTest = !Settings.EnabledBeforeTest; else Settings.Enabled = !Settings.Enabled; Mark(); }   // [revision 28] during the A/B test: the value restored at the end
            if (GUILayout.Button(Occlusion.Active ? (Occlusion.Paused ? "Occlusion: on (paused here)" : "Occlusion: on") : "Occlusion: off", stButton))
            {
                if (Occlusion.Active) Occlusion.Deactivate(); else Occlusion.Activate();
            }
            GUILayout.EndHorizontal();
            if (GUILayout.Button(statsOn ? "Statistics: on  (details on screen)" : "Statistics: off", stButton)) Settings.Statistics = !Settings.Statistics;
            if (statsOn)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(Settings.RealOcclusion ? "Hides: YES" : "Hides: measuring only", stButton))
                {
                    Settings.RealOcclusion = !Settings.RealOcclusion;
                    if (Settings.RealOcclusion && !Occlusion.Active) Occlusion.Activate();
                    Mark();
                }
                GUI.enabled = !abRunning;
                if (GUILayout.Button(abRunning ? "A/B test running..." : "Start A/B test (45 s)", stButton)) startAB();
                GUI.enabled = true;
                GUILayout.EndHorizontal();
                if (abRunning) GUILayout.Label("Keep the camera still until the test ends.", stSmall);
            }

            GUILayout.Label("Sizes are in 4K pixels, scaled to your screen (x" + Cull.screenScale.ToString("0.00") + ")", stSmall);
            GUILayout.Label("Decals", stTitle);
            Settings.DecalThreshold = Slider(Settings.DecalThreshold, Settings.PIXEL_MIN, Settings.PIXEL_MAX, 0.25f, "Minimum apparent height", " px");
            Settings.OrientedDecals = Checkbox(Settings.OrientedDecals, "Take orientation into account");

            GUILayout.Label("Props", stTitle);
            Settings.CullingProp = Checkbox(Settings.CullingProp, "Cull small props");
            Settings.PropThreshold = Slider(Settings.PropThreshold, Settings.PIXEL_MIN, Settings.PIXEL_MAX, 0.25f, "Minimum apparent size", " px");
            Settings.GroundPropThreshold = Slider(Settings.GroundPropThreshold, 0f, Settings.SIZE_MAX, 0.25f, "Grass and ground props: minimum height (0 = as props)", " px");
            Settings.ShadowThreshold = Slider(Settings.ShadowThreshold, 0f, Settings.PROP_SHADOW_MAX, 1f, "No prop shadow below (0 = never)", " px");
            if (statsOn) Settings.SkipLanes = Checkbox(Settings.SkipLanes, "Skip whole distant lanes");

            GUILayout.Label("Intersection Marking Tool", stTitle);
            Settings.CullingImt = Checkbox(Settings.CullingImt, "Cull small IMT markings");
            Settings.ImtThreshold = Slider(Settings.ImtThreshold, Settings.PIXEL_MIN, Settings.PIXEL_MAX, 0.25f, "Minimum apparent size", " px");

            GUILayout.Label("Trees, networks, shadows", stTitle);
            Settings.TreeThreshold = Slider(Settings.TreeThreshold, 0f, Settings.SIZE_MAX, 0.25f, "Small and medium trees: minimum size (0 = never)", " px");
            Settings.NetworkThreshold = Slider(Settings.NetworkThreshold, 0f, Settings.SIZE_MAX, 0.25f, "Networks: minimum cross-section (0 = never)", " px");
            Settings.SmallShadowThreshold = Slider(Settings.SmallShadowThreshold, 0f, Settings.SMALL_SHADOW_MAX, 0.5f, "Remove shadows smaller than (0 = never)", " px");

            GUILayout.Label("Buildings", stTitle);   // [revision 29]
            Settings.SkipDoubles = Checkbox(Settings.SkipDoubles, "Do not draw a second time the distant buildings already in the merged block of their square");
            Settings.FastViewTest = Checkbox(Settings.FastViewTest, "Faster test of what is inside the view (same result)");   // [revision 30]

            occlusionSection = GUILayout.Toggle(occlusionSection, occlusionSection ? " Occlusion culling  [close]" : " Occlusion culling  [open]", stTitle);
            if (occlusionSection)
            {
                Settings.TerrainOccluder = Checkbox(Settings.TerrainOccluder, "Terrain hides what is behind it");
                Settings.PoOccluders = Checkbox(Settings.PoOccluders, "Large Procedural Objects hide what is behind them");
                if (Settings.PoOccluders)
                    Settings.PoMinSize = Slider(Settings.PoMinSize, Settings.PO_SIZE_MIN, Settings.PO_SIZE_MAX, 1f, "PO occluders: minimum size", " m");
                Settings.AutoPause = Checkbox(Settings.AutoPause, "Pause automatically where it does not pay off");
                Settings.OcclusionResolution = (int)Slider(Settings.OcclusionResolution, 0f, Settings.RESOLUTION_MAX, 1f, "Precision (0 low, 1 medium, 2 high)", "");
                if (statsOn)
                {
                    GUILayout.Label("Advanced", stTitle);
                    Settings.Hysteresis = Checkbox(Settings.Hysteresis, "Hysteresis on size thresholds (prevents popping)");
                    Settings.ShadowOnly = Checkbox(Settings.ShadowOnly, "Hidden but shadow visible: draw the shadow only");
                    Settings.OccluderFootprint = Slider(Settings.OccluderFootprint * 100f, Settings.FALLBACK_MIN * 100f, Settings.FALLBACK_MAX * 100f, 5f, "Unreadable models: footprint used", " %") / 100f;
                    Settings.OccluderHeight = Slider(Settings.OccluderHeight * 100f, Settings.FALLBACK_MIN * 100f, Settings.FALLBACK_MAX * 100f, 5f, "Unreadable models: height used", " %") / 100f;
                    GUILayout.Label("Cores in use: " + (Occlusion.CoreCount > 0 ? Occlusion.CoreCount.ToString() : "-") + "  (change it in the ESC options, applies after restart)", stSmall);
                    GUILayout.Label("Categories that can be hidden:", stText);
                    for (int i = 0; i < Occlusion.CATEGORY_COUNT; i++)
                        Settings.OccCategory[i] = Checkbox(Settings.OccCategory[i], Occlusion.NAMES[i]);
                }
            }

            legendSection = GUILayout.Toggle(legendSection, legendSection ? " Keys  [close]" : " Keys  [open]", stTitle);
            if (legendSection)
            {
                GUILayout.Label(
                    "Ctrl+Shift+J   open / close this panel\n" +
                    "Ctrl+Shift+K   culling on / off\n" +
                    "Ctrl+Shift+L   on-screen statistics (also saved to file)\n" +
                    "Ctrl+Shift+Alt+U   occlusion: measuring on / off\n" +
                    "Ctrl+Shift+Alt+J   occlusion: really hide / measure only\n" +
                    "Ctrl+Shift+Alt+K   automatic A/B test (camera still)\n" +
                    "Ctrl+Shift+Alt+L   show the occlusion view over the game (red terrain, blue buildings, yellow PO)", stText);
            }

            if (statsOn || !UuiPresent) Settings.ButtonMF = Checkbox(Settings.ButtonMF, "Show the MF button on screen (if Unified UI is missing)");
            GUILayout.EndScrollView();
            GUI.DragWindow(new Rect(0, 0, 10000, Px(24)));
        }
    }
}
