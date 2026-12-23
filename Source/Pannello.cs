// In-game panel of the mod: opens from the "MF" button of Unified UI (or from the on-screen MF button if UUI is missing)
// or with Ctrl+Shift+M. All settings change live, without going through the ESC menu.
using System;
using System.Collections.Generic;
using System.Reflection;
using ColossalFramework.UI;
using UnityEngine;

namespace MoreFPS
{
    public static class Panel
    {
        public static bool Aperto;
        public static float LarghezzaFinestra { get { return 430f * S; } }   // [revision 15] for the on-screen statistics
        public static bool LayoutAttivo;
        const float S = 1.4f;                 // interface scale (everything 40% larger)
        static Rect finestra = new Rect(-1, 110, 430 * S, 640 * S);
        static Vector2 scorrimento;
        static bool sporco;
        static float prossimoSalvataggio;
        static GUIStyle stFinestra, stTitolo, stTesto, stPiccolo, stPulsante, stCasella, stSlider, stCursore, stChiudi;
        static Texture2D sfondo, sfondoTitolo;
        static bool sezOcclusione = true, sezLegenda = true;

        // ---------------------------------------------------------------- "MF" icon on black (40x40)
        const string ICONA_B64 = "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAYAAACM/rhtAAAElUlEQVR4XtVZv0srWRQ+E2OIYjBikWAhWAkrKdMoglpso5VgsWzhgGAkClr7B2ghFioKisVbUV4nosHiqSsIdoJFtBO0M/G3BiXGmFm+szl5k3EmGdk1+j643Jmb6znf/e4958yMCv2Ekr3U0A8PD3sdDodD9/uHIZPJZKampu6yDvJ4yA16JhYKhdRUKvVHIpEIaJrmNPzR/w32qShK2uPxRF0u1/f5+flvOp8aiDHJrq6uWp/PtxKLxX4/Pj6meDxOmqZx+0goisLN5/NRU1MT+f3+H/F4/M9IJHLNfnt6esqIyKGq6lYwGASbFBGliShT4gafKXAAF3DKciPq7+/v7ezsBLlnRVE0tOyWl6zX+X0GF3CCgA5N05RUKtUbjUZBBmp++LaaQXeUysAFnMDNEQ6HvYlE4reLiwucRRD+yCNXEFnfDnABJ3BzuN1uEHN+JjEjslyc4CZ57vNkswZzKkki/i+QRPwGyE16WB0B4zyzIDObY7Gtb2BJ0O6ZtDPPzhwrmBJ0Op3k8XhyhqHA3d2/pVLvDOMo15gLiFIPDw/0+vrKY3pbVmpj/PHxkVIp1Ih85BHERBBobm6mtbU1FHG+Lysro4mJCRofH2eH6XSax0BicnKSent7c2NAa2sroVwCYgt2YF9sCnCPRY6MjNDKygpf62GqYHl5OdXU1ORNHBoaopmZGV4pyMGw3++nvr4+qqqqyjfq/GnWzJYZqqurTcdNCcpDAkiADBSrq6uj7u5uWlpaYhWfn59JVVUmh9+xctlC/TEQW1Abto6Ojujy8jJHRsZPT09NA6xgFMMpDIgTqLi8vEwvLy/kdrtRw3O/YY7V46McHfSjo6MUiURM1TKecaBgHpTg2NjY4OtgMEjt7e1MBmo2NDSwkdXVVSb9EShIEKisrKSFhYXctgwMDDDBcDjM/cnJCW87FC0EUXdsbIx2dna4bW9vc7++vk5er9f+GdRHWEVFBUWjUVYpFApRW1sbBwbUhKogd3Z2ltseq6Qs44FAwJSIy+UyHS+qIICgmJ2d5eva2lqam5tjg8hbi4uLrLJdJBIJurq6ouvra+7RsEDJm0ZYBoleRSRiqLi/v895TYJmc3OTYrEYNTY2FuUHAtjmwcFBDhIJQAmg+/v792+xQFII8mBLSwurB8PT09O26qweqDK3t7dFF5TzbWempBoc5oODA17t1tYW7e3tsZpW22MGHBcsTnp5abKCZaKGUyRqQBJvMpnkMoaIfXp6ytkUklLOjIkatmSLpdTZfWO0LHXI+miA9NhqkEST4JFe5ujnAyh1elu4fw9MCaIU7e7u5hRE5AFYvT6NiMI3Nzc8XxTEOROILZRDbOv5+XnerhRDHkHZmsPDQ+ro6Hjzt8bnOrlHhJvNB6xsyeKKwVRB48EtZqzQfONvds+eoODTjF0UcvpeQkbYSjOfiV+GYP4r3NcAc3Ikk0m8IKftvBqWClkuaeaGDzSqqv5dX1+PsgGiJfuiZfyClvWdBhdw4o9HGHS5XH8FAgFIyu+Kn6GmzucruIATE/7qHzC//CfgX+IjuuBL/hviH2PxTTF/maTDAAAAAElFTkSuQmCC";
        static Texture2D icona;
        public static Texture2D Icona()
        {
            if (icona != null) return icona;
            icona = new Texture2D(40, 40, TextureFormat.RGBA32, false);
            try { icona.LoadImage(Convert.FromBase64String(ICONA_B64)); }
            catch (Exception) { }
            icona.name = "MoreFPS_MF";
            icona.filterMode = FilterMode.Bilinear;
            return icona;
        }

        // ---------------------------------------------------------------- Unified UI (via reflection, no dependency)
        static UIComponent pulsanteUui;
        public static bool UuiPresente;

        static int tentativiUui;
        static float prossimoTentativoUui;

        public static void RegistraUui()
        {
            if (pulsanteUui != null) return;
            UuiPresente = false;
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
                Action<bool> alClic = v => { Aperto = v; };
                object r = reg.Invoke(null, new object[] { "MoreFPS_MF", null, "More FPS", Icona(), alClic, null, null, null });
                pulsanteUui = r as UIComponent;
                UuiPresente = pulsanteUui != null;
            }
            catch (Exception e) { Debug.Log("[More FPS] Unified UI not available: " + e.Message); UuiPresente = false; }
        }

        public static void RilasciaUui()
        {
            try { if (pulsanteUui != null) UnityEngine.Object.Destroy(pulsanteUui.gameObject); } catch (Exception) { }
            pulsanteUui = null;
            UuiPresente = false;
            Aperto = false;
            tentativiUui = 0;
            NascondiScudo();
        }

        static void SincronizzaUui()
        {
            if (pulsanteUui == null) return;
            try
            {
                PropertyInfo p = pulsanteUui.GetType().GetProperty("IsActive");
                if (p != null && (bool)p.GetValue(pulsanteUui, null) != Aperto) p.SetValue(pulsanteUui, Aperto, null);
            }
            catch (Exception) { }
        }

        public static void Commuta()
        {
            Aperto = !Aperto;
            SincronizzaUui();
        }

        // ---------------------------------------------------------------- "shield": blocks the game clicks under the panel
        static UIPanel scudo;

        static void AggiornaScudo(bool mouseSopra)
        {
            try
            {
                if (scudo == null)
                {
                    UIView v = UIView.GetAView();
                    if (v == null) return;
                    scudo = (UIPanel)v.AddUIComponent(typeof(UIPanel));
                    scudo.name = "MoreFPS_Shield";
                    scudo.isInteractive = true;
                    scudo.backgroundSprite = "";
                    scudo.relativePosition = Vector3.zero;
                    scudo.isVisible = false;
                }
                if (mouseSopra)
                {
                    scudo.size = scudo.GetUIView().GetScreenResolution();
                    scudo.relativePosition = Vector3.zero;
                    if (!scudo.isVisible) { scudo.isVisible = true; scudo.BringToFront(); }
                }
                else if (scudo.isVisible) scudo.isVisible = false;
            }
            catch (Exception) { }
        }

        static void NascondiScudo()
        {
            try { if (scudo != null) scudo.isVisible = false; } catch (Exception) { }
        }

        public static void Distruggi()
        {
            if (sporco) { try { Settings.Salva(); } catch (Exception) { } sporco = false; }   // [revision 28] change made less than 1 s before leaving
            RilasciaUui();
            try { if (scudo != null) UnityEngine.Object.Destroy(scudo.gameObject); } catch (Exception) { }
            scudo = null;
        }

        // called by Update
        public static void Aggiorna()
        {
            Vector2 m = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            bool sopra = Aperto && finestra.Contains(m);
            if (!UuiPresente && Settings.PulsanteMF && RettangoloPulsante().Contains(m)) sopra = true;
            AggiornaScudo(sopra);
            // Unified UI may not be ready yet when the city finishes loading: retry for a few seconds
            if (!UuiPresente && tentativiUui < 10 && Time.realtimeSinceStartup >= prossimoTentativoUui)
            {
                tentativiUui++;
                prossimoTentativoUui = Time.realtimeSinceStartup + 2f;
                RegistraUui();
            }
            if (sporco && Time.realtimeSinceStartup >= prossimoSalvataggio) { Settings.Salva(); sporco = false; }
        }

        static Rect RettangoloPulsante() { return new Rect(Screen.width - 20 - 40 * S, 70, 40 * S, 40 * S); }

        // ---------------------------------------------------------------- drawing (called by OnGUI)
        static int Px(float v) { return Mathf.RoundToInt(v * S); }

        static void Stili()
        {
            if (stFinestra != null) return;
            sfondo = new Texture2D(1, 1); sfondo.SetPixel(0, 0, new Color(0.08f, 0.08f, 0.09f, 0.94f)); sfondo.Apply();
            sfondoTitolo = new Texture2D(1, 1); sfondoTitolo.SetPixel(0, 0, new Color(0.2f, 0.2f, 0.22f, 1f)); sfondoTitolo.Apply();
            stFinestra = new GUIStyle(GUI.skin.window);
            stFinestra.normal.background = sfondo; stFinestra.onNormal.background = sfondo;
            stFinestra.normal.textColor = Color.white; stFinestra.onNormal.textColor = Color.white;
            stFinestra.padding = new RectOffset(Px(10), Px(10), Px(26), Px(10));
            stFinestra.fontStyle = FontStyle.Bold; stFinestra.fontSize = Px(13);
            stTitolo = new GUIStyle(GUI.skin.label); stTitolo.fontStyle = FontStyle.Bold; stTitolo.normal.textColor = new Color(1f, 0.85f, 0.3f);
            stTitolo.fontSize = Px(13);
            stTitolo.normal.background = sfondoTitolo; stTitolo.padding = new RectOffset(Px(6), Px(6), Px(3), Px(3)); stTitolo.margin = new RectOffset(0, 0, Px(8), Px(4));
            stTesto = new GUIStyle(GUI.skin.label); stTesto.normal.textColor = new Color(0.92f, 0.92f, 0.92f); stTesto.wordWrap = true;
            stTesto.fontSize = Px(13);
            stPiccolo = new GUIStyle(stTesto); stPiccolo.fontSize = Px(11); stPiccolo.normal.textColor = new Color(0.75f, 0.75f, 0.75f);
            stPulsante = new GUIStyle(GUI.skin.button); stPulsante.fontSize = Px(13);
            stPulsante.padding = new RectOffset(Px(6), Px(6), Px(4), Px(4)); stPulsante.margin = new RectOffset(Px(3), Px(3), Px(3), Px(3));
            stChiudi = new GUIStyle(stPulsante); stChiudi.padding = new RectOffset(0, 0, 0, 0); stChiudi.margin = new RectOffset(0, 0, 0, 0);
            // checkbox drawn as text: Unity's one cannot be enlarged without distorting
            stCasella = new GUIStyle(stTesto); stCasella.wordWrap = true;
            stCasella.hover.textColor = new Color(1f, 0.95f, 0.6f);
            stCasella.padding = new RectOffset(Px(2), Px(2), Px(2), Px(2));
            stSlider = new GUIStyle(GUI.skin.horizontalSlider); stSlider.fixedHeight = Px(12);
            stCursore = new GUIStyle(GUI.skin.horizontalSliderThumb); stCursore.fixedWidth = Px(10); stCursore.fixedHeight = Px(12);
        }

        public static void Disegna(string statistiche, string occlusione, Action avviaAB, bool abInCorso)
        {
            Stili();
            if (!UuiPresente && Settings.PulsanteMF)
            {
                Rect rp = RettangoloPulsante();
                if (GUI.Button(rp, GUIContent.none, GUIStyle.none)) Commuta();
                GUI.DrawTexture(rp, Icona(), ScaleMode.ScaleToFit);
            }
            // the window uses GUILayout: it is drawn only when the layout pass is active (at most one
            // frame of delay after opening it from the button)
            if (!Aperto || !LayoutAttivo) return;
            if (finestra.x < 0) finestra.x = Screen.width - finestra.width - 20;
            finestra.width = 430 * S;
            finestra.height = Mathf.Min(760f * S, Screen.height - finestra.y - 40f);
            GUI.color = Color.white;
            finestra = GUI.Window(0x4D46, finestra, w => Contenuto(statistiche, occlusione, avviaAB, abInCorso), "More FPS  -  Ctrl+Shift+M", stFinestra);
            finestra.x = Mathf.Clamp(finestra.x, 0, Screen.width - 60);
            finestra.y = Mathf.Clamp(finestra.y, 0, Screen.height - 60);
        }

        static void Segna() { sporco = true; prossimoSalvataggio = Time.realtimeSinceStartup + 1f; }

        static bool Casella(bool v, string testo)
        {
            bool n = GUILayout.Button((v ? "[X]  " : "[   ]  ") + testo, stCasella) ? !v : v;
            if (n != v) Segna();
            return n;
        }

        static float Cursore(float v, float min, float max, float passo, string testo, string unita)
        {
            GUILayout.Label(testo + ":  " + v.ToString(passo >= 1f ? "0" : "0.##") + unita, stTesto);
            float n = GUILayout.HorizontalSlider(v, min, max, stSlider, stCursore);
            if (passo > 0f) n = Mathf.Round(n / passo) * passo;
            n = Mathf.Clamp(n, min, max);
            if (Math.Abs(n - v) > 1e-5f) Segna();
            GUILayout.Space(Px(6));
            return n;
        }

        static void Contenuto(string statistiche, string occlusione, Action avviaAB, bool abInCorso)
        {
            if (GUI.Button(new Rect(finestra.width - Px(28), Px(4), Px(22), Px(19)), "x", stChiudi)) { Aperto = false; SincronizzaUui(); }
            scorrimento = GUILayout.BeginScrollView(scorrimento);
            // [revision 15] two modes. Normal: clean, toggles and sliders. Statistics: in addition the test commands
            // and the advanced options; the detailed numbers are on screen, in sections (not repeated here)
            bool stat = Settings.Statistiche;

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Settings.ProvaAB ? (Settings.AttivoPrimaProva ? "Culling after test: ON" : "Culling after test: off") : Settings.Attivo ? (Occlusion.CullInPausa ? "Culling: ON (paused here)" : "Culling: ON") : "Culling: off", stPulsante)) { if (Settings.ProvaAB) Settings.AttivoPrimaProva = !Settings.AttivoPrimaProva; else Settings.Attivo = !Settings.Attivo; Segna(); }   // [revision 28] during the A/B test: the value restored at the end
            if (GUILayout.Button(Occlusion.Attiva ? (Occlusion.InPausa ? "Occlusion: on (paused here)" : "Occlusion: on") : "Occlusion: off", stPulsante))
            {
                if (Occlusion.Attiva) Occlusion.Ferma(); else Occlusion.Avvia();
            }
            GUILayout.EndHorizontal();
            if (GUILayout.Button(stat ? "Statistics: on  (details on screen)" : "Statistics: off", stPulsante)) Settings.Statistiche = !Settings.Statistiche;
            if (stat)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(Settings.OcclusioneReale ? "Hides: YES" : "Hides: measuring only", stPulsante))
                {
                    Settings.OcclusioneReale = !Settings.OcclusioneReale;
                    if (Settings.OcclusioneReale && !Occlusion.Attiva) Occlusion.Avvia();
                    Segna();
                }
                GUI.enabled = !abInCorso;
                if (GUILayout.Button(abInCorso ? "A/B test running..." : "Start A/B test (45 s)", stPulsante)) avviaAB();
                GUI.enabled = true;
                GUILayout.EndHorizontal();
                if (abInCorso) GUILayout.Label("Keep the camera still until the test ends.", stPiccolo);
            }

            GUILayout.Label("Sizes are in 4K pixels, scaled to your screen (x" + Cull.scalaSchermo.ToString("0.00") + ")", stPiccolo);
            GUILayout.Label("Decals", stTitolo);
            Settings.SogliaDecal = Cursore(Settings.SogliaDecal, 0.25f, 16f, 0.25f, "Minimum apparent height", " px");
            Settings.DecalOrientate = Casella(Settings.DecalOrientate, "Take orientation into account");

            GUILayout.Label("Props", stTitolo);
            Settings.CullingProp = Casella(Settings.CullingProp, "Cull small props");
            Settings.SogliaProp = Cursore(Settings.SogliaProp, 0.25f, 16f, 0.25f, "Minimum apparent size", " px");
            Settings.SogliaErba = Cursore(Settings.SogliaErba, 0f, 16f, 0.25f, "Grass and ground props: minimum height (0 = as props)", " px");
            Settings.SogliaOmbra = Cursore(Settings.SogliaOmbra, 0f, 64f, 1f, "No prop shadow below (0 = never)", " px");
            if (stat) Settings.SaltaCorsie = Casella(Settings.SaltaCorsie, "Skip whole distant lanes");

            GUILayout.Label("Intersection Marking Tool", stTitolo);
            Settings.CullingImt = Casella(Settings.CullingImt, "Cull small IMT markings");
            Settings.SogliaImt = Cursore(Settings.SogliaImt, 0.25f, 16f, 0.25f, "Minimum apparent size", " px");

            GUILayout.Label("Trees, networks, shadows", stTitolo);
            Settings.SogliaAlberi = Cursore(Settings.SogliaAlberi, 0f, 16f, 0.25f, "Small and medium trees: minimum size (0 = never)", " px");
            Settings.SogliaReti = Cursore(Settings.SogliaReti, 0f, 16f, 0.25f, "Networks: minimum cross-section (0 = never)", " px");
            Settings.SogliaOmbraTutti = Cursore(Settings.SogliaOmbraTutti, 0f, 32f, 0.5f, "Remove shadows smaller than (0 = never)", " px");

            GUILayout.Label("Buildings", stTitolo);   // [revision 29]
            Settings.SaltaDoppi = Casella(Settings.SaltaDoppi, "Do not draw a second time the distant buildings already in the merged block of their square");
            Settings.InquadraturaVeloce = Casella(Settings.InquadraturaVeloce, "Faster test of what is inside the view (same result)");   // [revision 30]

            sezOcclusione = GUILayout.Toggle(sezOcclusione, sezOcclusione ? " Occlusion culling  [close]" : " Occlusion culling  [open]", stTitolo);
            if (sezOcclusione)
            {
                Settings.TerrenoOstacolo = Casella(Settings.TerrenoOstacolo, "Terrain hides what is behind it");
                Settings.OstacoliPo = Casella(Settings.OstacoliPo, "Large Procedural Objects hide what is behind them");
                if (Settings.OstacoliPo)
                    Settings.PoMinSize = Cursore(Settings.PoMinSize, 4f, 40f, 1f, "PO occluders: minimum size", " m");
                Settings.PausaAutomatica = Casella(Settings.PausaAutomatica, "Pause automatically where it does not pay off");
                Settings.RisoluzioneOcclusione = (int)Cursore(Settings.RisoluzioneOcclusione, 0f, 2f, 1f, "Precision (0 low, 1 medium, 2 high)", "");
                if (stat)
                {
                    GUILayout.Label("Advanced", stTitolo);
                    Settings.Isteresi = Casella(Settings.Isteresi, "Hysteresis on size thresholds (prevents popping)");
                    Settings.SoloOmbra = Casella(Settings.SoloOmbra, "Hidden but shadow visible: draw the shadow only");
                    Settings.OstacoliPianta = Cursore(Settings.OstacoliPianta * 100f, 50f, 100f, 5f, "Unreadable models: footprint used", " %") / 100f;
                    Settings.OstacoliAltezza = Cursore(Settings.OstacoliAltezza * 100f, 50f, 100f, 5f, "Unreadable models: height used", " %") / 100f;
                    GUILayout.Label("Cores in use: " + (Occlusion.NumeroCore > 0 ? Occlusion.NumeroCore.ToString() : "-") + "  (change it in the ESC options, applies after restart)", stPiccolo);
                    GUILayout.Label("Categories that can be hidden:", stTesto);
                    for (int i = 0; i < Occlusion.NCAT; i++)
                        Settings.OccCategoria[i] = Casella(Settings.OccCategoria[i], Occlusion.NOMI[i]);
                }
            }

            sezLegenda = GUILayout.Toggle(sezLegenda, sezLegenda ? " Keys  [close]" : " Keys  [open]", stTitolo);
            if (sezLegenda)
            {
                GUILayout.Label(
                    "Ctrl+Shift+M   open / close this panel\n" +
                    "Ctrl+Shift+K   culling on / off\n" +
                    "Ctrl+Shift+L   on-screen statistics (also saved to file)\n" +
                    "Ctrl+Shift+U   occlusion: measuring on / off\n" +
                    "Ctrl+Shift+J   occlusion: really hide / measure only\n" +
                    "Ctrl+Shift+B   automatic A/B test (camera still)\n" +
                    "Ctrl+Shift+V   show the occlusion view over the game (red terrain, blue buildings, yellow PO)\n" +
                    "\nSeparate mod CS1 Profiler:\n" +
                    "Ctrl+Shift+P   basic measurement (20 s)\n" +
                    "Ctrl+Shift+O   full measurement (20 s)", stTesto);
            }

            if (stat || !UuiPresente) Settings.PulsanteMF = Casella(Settings.PulsanteMF, "Show the MF button on screen (if Unified UI is missing)");
            GUILayout.EndScrollView();
            GUI.DragWindow(new Rect(0, 0, 10000, Px(24)));
        }
    }
}
