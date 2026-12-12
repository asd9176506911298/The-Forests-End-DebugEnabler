using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using Cinemachine;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace DebugMenuEnabler
{
    [BepInPlugin("com.local.debugmenuenabler", "DebugMenuEnabler", "1.6.0")]
    public class Plugin : BaseUnityPlugin
    {
        // ---- Free move settings ----
        private const float MoveSpeed = 15f;        // units per second
        private const float BoostMultiplier = 3f;   // while holding Left Shift

        // ---- Zoom settings ----
        private const float ZoomStep = 0.9f;        // multiplier per scroll notch (zoom in)
        private const float ZoomMin = 0.1f;
        private const float ZoomMax = 80f;

        // ---- Collider overlay settings ----
        private const float RefreshInterval = 0.5f; // seconds between collider scans
        private const float LineWidth = 2f;         // pixels
        private const int CircleSegments = 24;
        private const int MaxHoverLabels = 8;

        // ---- Scene window ----
        private const int SceneWindowId = 0x5CE11E;

        private static readonly Color PlayerColor  = new Color(0f, 1f, 1f, 0.95f);
        private static readonly Color TriggerColor = new Color(0f, 1f, 0f, 0.8f);
        private static readonly Color SolidColor   = new Color(1f, 0.15f, 0.15f, 0.9f);
        private static readonly Color HoverColor   = new Color(1f, 1f, 0f, 1f);

        // free move state
        private bool freeMoveApplied;
        private readonly List<Collider2D> disabledColliders = new List<Collider2D>();

        // overlay state
        private bool showColliders = false;   // F4: all collider outlines
        private bool showLabels = false;      // F5: hover label only (no extra drawing)
        private float nextRefreshTime;
        private readonly List<Collider2D> cachedColliders = new List<Collider2D>();
        private readonly List<bool> cachedIsPlayer = new List<bool>();

        // hover state
        private readonly List<Collider2D> hoverHits = new List<Collider2D>();
        private Vector2 mouseScreenPos;

        // zoom state
        private float zoomFactor = 1f;
        private CinemachineVirtualCamera zoomVc;
        private float zoomBase;
        private bool zoomApplied;

        // pan state (world units, applied to the camera transform right before rendering)
        private Vector2 panOffset;
        private bool panApplied;
        private Vector2 panAppliedOffset;
        private Vector3 panAppliedPos;
        private Camera panCam;

        // cursor override state (Ctrl / Alt held, or scene window open)
        private bool cursorOverride;
        private bool savedCursorVisible;
        private CursorLockMode savedCursorLock;

        // scene window state (F6)
        private bool showSceneWindow;
        // saved position (F2 = save, F3 = teleport back)
        private bool hasSavedPosition;
        private Vector3 savedPosition;
        private string savedSceneName;

        // on-screen toast
        private string toastText = "";
        private float toastUntil;
        private Rect sceneWindowRect = new Rect(20f, 60f, 340f, 400f);
        private Vector2 sceneScroll;
        private List<string> sceneNames;

        // GUI resources (created lazily inside OnGUI)
        private GUIStyle labelStyle;
        private Texture2D labelBackground;

        private void Awake()
        {
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private void OnDestroy()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            SceneManager.sceneLoaded -= OnSceneLoaded;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // Force a collider rescan for the new scene.
            nextRefreshTime = 0f;

            if (mode == LoadSceneMode.Single)
            {
                // Cameras are new: drop zoom / pan state tied to the old scene.
                zoomFactor = 1f;
                zoomVc = null;
                zoomApplied = false;
                panOffset = Vector2.zero;
                panApplied = false;
                cachedColliders.Clear();
                cachedIsPlayer.Clear();
            }
            Logger.LogInfo("Scene loaded: " + scene.name + " (" + mode + ")");
        }

        private void Update()
        {
            // Undo last frame's camera shift before the game / Cinemachine update the camera.
            RevertPan();

            var kb = Keyboard.current;
            var mouse = Mouse.current;

            if (kb != null)
            {
                if (kb.backquoteKey.wasPressedThisFrame)
                    ToggleDebugMenu();

                // N: toggle GameManager.DebugFreeMoveActive
                if (kb.nKey.wasPressedThisFrame && GameManager.Instance != null)
                {
                    var gm = GameManager.Instance;
                    gm.DebugFreeMoveActive = !gm.DebugFreeMoveActive;
                    Logger.LogInfo("DebugFreeMoveActive = " + gm.DebugFreeMoveActive);
                }

                // F2: save current player position
                if (kb.f2Key.wasPressedThisFrame)
                    SavePosition();

                // F3: teleport to saved position
                if (kb.f3Key.wasPressedThisFrame)
                    TeleportToSavedPosition();

                // F4: toggle collider outlines
                if (kb.f4Key.wasPressedThisFrame)
                {
                    showColliders = !showColliders;
                    Logger.LogInfo("Collider outlines = " + showColliders);
                }

                // F5: toggle hover labels
                if (kb.f5Key.wasPressedThisFrame)
                {
                    showLabels = !showLabels;
                    Logger.LogInfo("Hover labels = " + showLabels);
                }

                // F6: toggle scene window
                if (kb.f6Key.wasPressedThisFrame)
                {
                    showSceneWindow = !showSceneWindow;
                    if (showSceneWindow)
                        sceneNames = null; // rebuild list
                }
            }

            HandleCtrlMouseShortcuts(kb, mouse);
            HandleAltMouseShortcuts(kb, mouse);
            UpdateFreeMove(kb);
            RefreshColliderCache();
            UpdateHover(mouse);
            ApplyZoom();
            UpdateCursorOverride(kb);
        }

        private void LateUpdate()
        {
            // Re-apply after the game's own Update so our values win.
            ApplyZoom();
            UpdateCursorOverride(Keyboard.current);
        }

        // ---------------------------------------------------------------
        // Cursor: show the mouse while Ctrl/Alt is held or the scene window is open
        // ---------------------------------------------------------------
        private static bool IsCtrl(Keyboard kb)
        {
            return kb != null && (kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed);
        }

        private static bool IsAlt(Keyboard kb)
        {
            return kb != null && (kb.leftAltKey.isPressed || kb.rightAltKey.isPressed);
        }

        private void UpdateCursorOverride(Keyboard kb)
        {
            bool want = IsCtrl(kb) || IsAlt(kb) || showSceneWindow;

            if (want)
            {
                if (!cursorOverride)
                {
                    cursorOverride = true;
                    savedCursorVisible = Cursor.visible;
                    savedCursorLock = Cursor.lockState;
                }
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }
            else if (cursorOverride)
            {
                cursorOverride = false;

                // Keep the cursor if the debug menu is open, otherwise restore the game's state.
                if (IsDebugMenuVisible())
                {
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                }
                else
                {
                    Cursor.visible = savedCursorVisible;
                    Cursor.lockState = savedCursorLock;
                }
            }
        }

        // ---------------------------------------------------------------
        // Ctrl + wheel: zoom, Ctrl + middle: reset zoom,
        // Ctrl + left click: teleport player to mouse position
        // ---------------------------------------------------------------
        private void HandleCtrlMouseShortcuts(Keyboard kb, Mouse mouse)
        {
            if (kb == null || mouse == null || !IsCtrl(kb))
                return;

            float scroll = mouse.scroll.ReadValue().y;
            if (Mathf.Abs(scroll) > 0.01f)
            {
                // Scroll up = zoom in (smaller camera distance / ortho size).
                zoomFactor *= scroll > 0f ? ZoomStep : 1f / ZoomStep;
                zoomFactor = Mathf.Clamp(zoomFactor, ZoomMin, ZoomMax);
            }

            if (mouse.middleButton.wasPressedThisFrame)
            {
                zoomFactor = 1f;
                RestoreZoom();
                Logger.LogInfo("Camera zoom reset");
            }

            if (mouse.leftButton.wasPressedThisFrame)
                TeleportPlayerToMouse(mouse);
        }

        private void TeleportPlayerToMouse(Mouse mouse)
        {
            var cam = Camera.main;
            var gm = GameManager.Instance;
            var player = gm != null ? gm.PlayerInstance : null;
            if (cam == null || player == null)
                return;

            Vector2 sp = mouse.position.ReadValue();
            float depth = Mathf.Abs(cam.transform.position.z - player.transform.position.z);

            // The camera is unshifted here, so add the pan to match what is on screen.
            Vector3 world = cam.ScreenToWorldPoint(new Vector3(sp.x, sp.y, depth));
            world += (Vector3)panOffset;
            world.z = player.transform.position.z;

            player.transform.position = world;
            player.velocity = Vector2.zero;
            player.targetVelocity = Vector2.zero;
            if (player.rb != null)
            {
                player.rb.position = world;
                player.rb.linearVelocity = Vector2.zero;
            }
            Logger.LogInfo("Teleported player to " + world);
        }
        
        // ---------------------------------------------------------------
        // Saved position (F2 / F3)
        // ---------------------------------------------------------------
        private void SavePosition()
        {
            var gm = GameManager.Instance;
            var player = gm != null ? gm.PlayerInstance : null;
            if (player == null)
            {
                ShowToast("Save failed: no player");
                return;
            }

            savedPosition = player.transform.position;
            savedSceneName = SceneManager.GetActiveScene().name;
            hasSavedPosition = true;

            ShowToast("Position saved: " + savedSceneName + " " + FormatPos(savedPosition));
        }

        private void TeleportToSavedPosition()
        {
            if (!hasSavedPosition)
            {
                ShowToast("No saved position (press F2 first)");
                return;
            }

            var gm = GameManager.Instance;
            var player = gm != null ? gm.PlayerInstance : null;
            if (player == null)
            {
                ShowToast("Teleport failed: no player");
                return;
            }

            // A position only makes sense inside the scene it was saved in.
            string currentScene = SceneManager.GetActiveScene().name;
            if (currentScene != savedSceneName)
            {
                ShowToast("Saved in scene " + savedSceneName + " (now in " + currentScene + ")");
                return;
            }

            player.transform.position = savedPosition;
            player.velocity = Vector2.zero;
            player.targetVelocity = Vector2.zero;
            if (player.rb != null)
            {
                player.rb.position = savedPosition;
                player.rb.linearVelocity = Vector2.zero;
            }

            ShowToast("Teleported to " + FormatPos(savedPosition));
        }

        private static string FormatPos(Vector3 p)
        {
            return "(" + p.x.ToString("F1") + ", " + p.y.ToString("F1") + ")";
        }

        private void ShowToast(string text)
        {
            toastText = text;
            toastUntil = Time.unscaledTime + 2f;
            Logger.LogInfo(text);
        }

        // ---------------------------------------------------------------
        // Alt + left drag: pan camera, Alt + middle: reset pan
        // ---------------------------------------------------------------
        private void HandleAltMouseShortcuts(Keyboard kb, Mouse mouse)
        {
            if (kb == null || mouse == null || !IsAlt(kb))
                return;

            if (mouse.middleButton.wasPressedThisFrame)
            {
                panOffset = Vector2.zero;
                Logger.LogInfo("Camera pan reset");
            }

            if (mouse.leftButton.isPressed)
            {
                var cam = Camera.main;
                var gm = GameManager.Instance;
                if (cam == null)
                    return;

                Vector2 delta = mouse.delta.ReadValue();
                if (delta == Vector2.zero)
                    return;

                float planeZ = (gm != null && gm.PlayerInstance != null)
                    ? gm.PlayerInstance.transform.position.z : 0f;
                float depth = Mathf.Abs(cam.transform.position.z - planeZ);

                Vector2 sp = mouse.position.ReadValue();
                Vector3 now  = cam.ScreenToWorldPoint(new Vector3(sp.x, sp.y, depth));
                Vector3 prev = cam.ScreenToWorldPoint(new Vector3(sp.x - delta.x, sp.y - delta.y, depth));

                // Dragging the scene with the mouse = moving the camera the opposite way.
                panOffset += (Vector2)(prev - now);
            }
        }

        // Called by URP right before a camera is culled and rendered.
        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera cam)
        {
            if (panOffset == Vector2.zero || cam == null || cam != Camera.main)
                return;

            // Already shifted this frame (camera rendered twice)?
            if (panApplied && panCam == cam &&
                (cam.transform.position - panAppliedPos).sqrMagnitude < 1e-8f)
                return;

            panCam = cam;
            panAppliedOffset = panOffset;
            cam.transform.position += (Vector3)panOffset;
            panAppliedPos = cam.transform.position;
            panApplied = true;
        }

        private void RevertPan()
        {
            if (!panApplied)
                return;
            panApplied = false;

            // Only revert if nobody has overwritten the camera position since we shifted it
            // (Cinemachine writes an absolute position, so it already removed our shift).
            if (panCam != null &&
                (panCam.transform.position - panAppliedPos).sqrMagnitude < 1e-8f)
            {
                panCam.transform.position -= (Vector3)panAppliedOffset;
            }
        }

        // ---------------------------------------------------------------
        // Camera zoom via Cinemachine (ortho size or FramingTransposer distance)
        // ---------------------------------------------------------------
        private void ApplyZoom()
        {
            var cs = CameraSystem.Instance;
            var camGo = cs != null ? cs.CurrentCamera : null;
            if (camGo == null)
                return;

            var vc = camGo.GetComponent<CinemachineVirtualCamera>();
            if (vc == null)
                return;

            var tr = vc.GetCinemachineComponent<CinemachineFramingTransposer>();
            bool ortho = vc.m_Lens.Orthographic;
            if (!ortho && tr == null)
                return;

            float current = ortho ? vc.m_Lens.OrthographicSize : tr.m_CameraDistance;

            if (vc != zoomVc)
            {
                // Camera changed: put the previous camera back, then start tracking the new one.
                RestoreZoom();
                zoomVc = vc;
                zoomBase = current;
            }
            else if (Mathf.Approximately(zoomFactor, 1f) && !zoomApplied)
            {
                // Not zooming: follow whatever value the game uses.
                zoomBase = current;
            }

            if (Mathf.Approximately(zoomFactor, 1f))
            {
                if (zoomApplied)
                    RestoreZoom();
                return;
            }

            SetZoomValue(vc, tr, ortho, zoomBase * zoomFactor);
            zoomApplied = true;
        }

        private void RestoreZoom()
        {
            if (zoomVc != null && zoomApplied)
            {
                var tr = zoomVc.GetCinemachineComponent<CinemachineFramingTransposer>();
                SetZoomValue(zoomVc, tr, zoomVc.m_Lens.Orthographic, zoomBase);
            }
            zoomApplied = false;
        }

        private static void SetZoomValue(CinemachineVirtualCamera vc,
            CinemachineFramingTransposer tr, bool ortho, float value)
        {
            if (ortho)
            {
                var lens = vc.m_Lens;           // struct: copy, modify, assign back
                lens.OrthographicSize = value;
                vc.m_Lens = lens;
            }
            else if (tr != null)
            {
                tr.m_CameraDistance = value;
            }
        }

        // ---------------------------------------------------------------
        // Free move. The game only sets GameManager.DebugFreeMoveActive
        // (which disables camera panning); nothing sets
        // DebugFreeMove.FreeMoving, so the movement is implemented here.
        // ---------------------------------------------------------------
        private void UpdateFreeMove(Keyboard kb)
        {
            var gm = GameManager.Instance;
            var player = gm != null ? gm.PlayerInstance : null;
            if (player == null)
            {
                freeMoveApplied = false;
                disabledColliders.Clear();
                return;
            }

            bool wanted = gm.DebugFreeMoveActive;

            if (wanted && !freeMoveApplied)
                EnterFreeMove(player);
            else if (!wanted && freeMoveApplied)
                ExitFreeMove(player);

            if (!freeMoveApplied || kb == null)
                return;

            // WASD or arrow keys. The game's own movement is blocked while
            // FreeMoving is true (PlayerController.CanMove() == false).
            Vector2 dir = Vector2.zero;
            if (kb.wKey.isPressed || kb.upArrowKey.isPressed)    dir.y += 1f;
            if (kb.sKey.isPressed || kb.downArrowKey.isPressed)  dir.y -= 1f;
            if (kb.aKey.isPressed || kb.leftArrowKey.isPressed)  dir.x -= 1f;
            if (kb.dKey.isPressed || kb.rightArrowKey.isPressed) dir.x += 1f;

            float speed = MoveSpeed * (kb.leftShiftKey.isPressed ? BoostMultiplier : 1f);

            // Cancel the game's own physics so gravity does not drag us down.
            player.velocity = Vector2.zero;
            player.targetVelocity = Vector2.zero;
            if (player.rb != null)
                player.rb.linearVelocity = Vector2.zero;

            player.transform.position +=
                (Vector3)(dir.normalized * speed * Time.unscaledDeltaTime);
        }

        private void EnterFreeMove(PlayerController player)
        {
            freeMoveApplied = true;

            // Makes CanMove() and CanDamagePlayer() return false in the game.
            if (player.freeMove != null)
                player.freeMove.FreeMoving = true;

            // Pass through walls.
            disabledColliders.Clear();
            foreach (var c in player.GetComponentsInChildren<Collider2D>())
            {
                if (c.enabled && !c.isTrigger)
                {
                    c.enabled = false;
                    disabledColliders.Add(c);
                }
            }
            Logger.LogInfo("Free move ON (WASD/arrows, Shift = boost)");
        }

        private void ExitFreeMove(PlayerController player)
        {
            freeMoveApplied = false;

            if (player.freeMove != null)
                player.freeMove.FreeMoving = false;

            foreach (var c in disabledColliders)
                if (c != null) c.enabled = true;
            disabledColliders.Clear();

            Logger.LogInfo("Free move OFF");
        }

        // ---------------------------------------------------------------
        // Collider scan + hover detection
        // ---------------------------------------------------------------
        private void RefreshColliderCache()
        {
            if (!showColliders || Time.unscaledTime < nextRefreshTime)
                return;
            nextRefreshTime = Time.unscaledTime + RefreshInterval;

            cachedColliders.Clear();
            cachedIsPlayer.Clear();

            foreach (var c in FindObjectsByType<Collider2D>(FindObjectsSortMode.None))
            {
                if (c == null || !c.enabled || !c.gameObject.activeInHierarchy)
                    continue;
                // Tilemap colliders only have a huge bounding box as a fallback shape;
                // their real outline is drawn by the CompositeCollider2D they feed into.
                if (c.GetType().Name == "TilemapCollider2D")
                    continue;

                cachedColliders.Add(c);
                cachedIsPlayer.Add(c.GetComponentInParent<PlayerController>() != null);
            }
        }

        private void UpdateHover(Mouse mouse)
        {
            hoverHits.Clear();
            var cam = Camera.main;
            if (!showLabels || mouse == null || cam == null)
                return;

            mouseScreenPos = mouse.position.ReadValue();

            float depth = Mathf.Abs(cam.transform.position.z);
            Vector3 world = cam.ScreenToWorldPoint(new Vector3(mouseScreenPos.x, mouseScreenPos.y, depth));
            world += (Vector3)panOffset; // camera is unshifted during Update

            foreach (var h in Physics2D.OverlapPointAll(world))
            {
                if (h != null)
                    hoverHits.Add(h);
            }
        }

        // ---------------------------------------------------------------
        // Scene window (F6)
        // ---------------------------------------------------------------
        private void BuildSceneList()
        {
            sceneNames = new List<string>();
            int count = SceneManager.sceneCountInBuildSettings;
            for (int i = 0; i < count; i++)
            {
                string path = SceneUtility.GetScenePathByBuildIndex(i);
                sceneNames.Add(Path.GetFileNameWithoutExtension(path));
            }
        }

        private void DrawSceneWindow(int id)
        {
            if (sceneNames == null)
                BuildSceneList();

            string active = SceneManager.GetActiveScene().name;

            GUILayout.Label("Active: " + active);

            sceneScroll = GUILayout.BeginScrollView(sceneScroll, GUILayout.Height(320f));
            foreach (string name in sceneNames)
            {
                bool loaded = SceneManager.GetSceneByName(name).isLoaded;

                GUILayout.BeginHorizontal();
                GUILayout.Label((loaded ? "\u25CF " : "    ") + name, GUILayout.Width(190f));

                if (GUILayout.Button("Single", GUILayout.Width(60f)))
                    LoadScene(name, LoadSceneMode.Single);

                if (GUILayout.Button("Additive", GUILayout.Width(70f)))
                    LoadScene(name, LoadSceneMode.Additive);
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();

            // Drag the window by its title bar.
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 20f));
        }

        private void LoadScene(string sceneName, LoadSceneMode mode)
        {
            Logger.LogInfo("Loading scene " + sceneName + " (" + mode + ")");
            SceneManager.LoadScene(sceneName, mode);

            if (mode == LoadSceneMode.Single)
                showSceneWindow = false;
        }

        // ---------------------------------------------------------------
        // Overlay drawing (IMGUI, independent of the render pipeline)
        // ---------------------------------------------------------------
        private void OnGUI()
        {
            // The window needs Layout + Repaint + input events, so draw it first.
            if (showSceneWindow)
            {
                sceneWindowRect = GUILayout.Window(SceneWindowId, sceneWindowRect,
                    DrawSceneWindow, "Scenes (F6)");
            }

            // Toast message (shown for 2 seconds)
            if (Event.current.type == EventType.Repaint && Time.unscaledTime < toastUntil)
            {
                EnsureGuiResources();
                var toastSize = labelStyle.CalcSize(new GUIContent(toastText));
                GUI.color = Color.white;
                GUI.Label(new Rect((Screen.width - toastSize.x) * 0.5f, 40f, toastSize.x, toastSize.y),
                        toastText, labelStyle);
}

            if (Event.current.type != EventType.Repaint)
                return;
            if (!showColliders && !showLabels)
                return;

            var cam = Camera.main;
            if (cam == null)
                return;

            EnsureGuiResources();

            var oldColor = GUI.color;
            var oldMatrix = GUI.matrix;

            if (showColliders)
            {
                for (int i = 0; i < cachedColliders.Count; i++)
                {
                    var c = cachedColliders[i];
                    if (c == null || !c.enabled)
                        continue;

                    if (!IsBoundsVisible(cam, c.bounds))
                        continue;

                    Color color = cachedIsPlayer[i] ? PlayerColor
                                : c.isTrigger ? TriggerColor
                                : SolidColor;

                    DrawCollider(cam, c, color);
                }
            }

            if (showLabels)
            {
                // Highlight hovered colliders (skip tilemap colliders: bounds would be huge).
                foreach (var h in hoverHits)
                {
                    if (h == null || h.GetType().Name == "TilemapCollider2D")
                        continue;
                    DrawCollider(cam, h, HoverColor);
                }
            }

            GUI.color = oldColor;
            GUI.matrix = oldMatrix;

            if (showLabels)
                DrawHoverLabels();
        }

        private void EnsureGuiResources()
        {
            if (labelBackground == null)
            {
                labelBackground = new Texture2D(1, 1);
                labelBackground.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.8f));
                labelBackground.Apply();
            }
            if (labelStyle == null)
            {
                labelStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 14,
                    wordWrap = false,
                    richText = false,
                    padding = new RectOffset(6, 6, 4, 4)
                };
                labelStyle.normal.textColor = Color.white;
                labelStyle.normal.background = labelBackground;
            }
        }

        private void DrawHoverLabels()
        {
            if (hoverHits.Count == 0)
                return;

            var sb = new StringBuilder();
            int shown = 0;
            foreach (var h in hoverHits)
            {
                if (h == null) continue;
                if (shown >= MaxHoverLabels)
                {
                    sb.AppendLine("... +" + (hoverHits.Count - shown) + " more");
                    break;
                }

                sb.Append(GetPath(h.transform))
                  .Append("  [").Append(h.GetType().Name).Append("]")
                  .Append("  layer=").Append(LayerMask.LayerToName(h.gameObject.layer))
                  .Append(h.isTrigger ? "  trigger" : "")
                  .AppendLine();
                shown++;
            }

            string text = sb.ToString().TrimEnd();
            var content = new GUIContent(text);
            Vector2 size = labelStyle.CalcSize(content);

            // Mouse position uses bottom-left origin; IMGUI uses top-left.
            float x = mouseScreenPos.x + 16f;
            float y = Screen.height - mouseScreenPos.y + 16f;
            x = Mathf.Min(x, Screen.width - size.x - 4f);
            y = Mathf.Min(y, Screen.height - size.y - 4f);

            GUI.color = Color.white;
            GUI.Label(new Rect(x, y, size.x, size.y), content, labelStyle);
        }

        private static string GetPath(Transform t)
        {
            var parts = new List<string>();
            while (t != null)
            {
                parts.Add(t.name);
                t = t.parent;
            }
            parts.Reverse();
            return string.Join("/", parts);
        }

        private static bool IsBoundsVisible(Camera cam, Bounds b)
        {
            Vector3 min = cam.WorldToViewportPoint(b.min);
            Vector3 max = cam.WorldToViewportPoint(b.max);
            return max.x >= 0f && min.x <= 1f && max.y >= 0f && min.y <= 1f;
        }

        private void DrawCollider(Camera cam, Collider2D c, Color color)
        {
            var t = c.transform;

            if (c is BoxCollider2D box)
            {
                Vector2 h = box.size * 0.5f;
                Vector2 o = box.offset;
                DrawLoop(cam, new[]
                {
                    t.TransformPoint(o + new Vector2(-h.x, -h.y)),
                    t.TransformPoint(o + new Vector2( h.x, -h.y)),
                    t.TransformPoint(o + new Vector2( h.x,  h.y)),
                    t.TransformPoint(o + new Vector2(-h.x,  h.y)),
                }, color);
            }
            else if (c is CircleCollider2D circle)
            {
                float scale = Mathf.Max(Mathf.Abs(t.lossyScale.x), Mathf.Abs(t.lossyScale.y));
                Vector3 center = t.TransformPoint(circle.offset);
                float r = circle.radius * scale;
                var pts = new Vector3[CircleSegments];
                for (int i = 0; i < CircleSegments; i++)
                {
                    float a = i * Mathf.PI * 2f / CircleSegments;
                    pts[i] = center + new Vector3(Mathf.Cos(a) * r, Mathf.Sin(a) * r, 0f);
                }
                DrawLoop(cam, pts, color);
            }
            else if (c is PolygonCollider2D poly)
            {
                for (int p = 0; p < poly.pathCount; p++)
                    DrawLoop(cam, ToWorld(t, poly.GetPath(p), poly.offset), color);
            }
            else if (c is CompositeCollider2D comp)
            {
                var buffer = new List<Vector2>();
                for (int p = 0; p < comp.pathCount; p++)
                {
                    comp.GetPath(p, buffer);
                    DrawLoop(cam, ToWorld(t, buffer.ToArray(), comp.offset), color);
                }
            }
            else if (c is EdgeCollider2D edge)
            {
                DrawLine3D(cam, ToWorld(t, edge.points, edge.offset), color, false);
            }
            else
            {
                // Capsule and any other type: draw the axis-aligned bounds.
                Bounds b = c.bounds;
                DrawLoop(cam, new[]
                {
                    new Vector3(b.min.x, b.min.y, b.center.z),
                    new Vector3(b.max.x, b.min.y, b.center.z),
                    new Vector3(b.max.x, b.max.y, b.center.z),
                    new Vector3(b.min.x, b.max.y, b.center.z),
                }, color);
            }
        }

        private static Vector3[] ToWorld(Transform t, Vector2[] localPoints, Vector2 offset)
        {
            var result = new Vector3[localPoints.Length];
            for (int i = 0; i < localPoints.Length; i++)
                result[i] = t.TransformPoint(localPoints[i] + offset);
            return result;
        }

        private void DrawLoop(Camera cam, Vector3[] worldPoints, Color color)
        {
            DrawLine3D(cam, worldPoints, color, true);
        }

        private void DrawLine3D(Camera cam, Vector3[] worldPoints, Color color, bool closed)
        {
            int n = worldPoints.Length;
            if (n < 2) return;

            int segments = closed ? n : n - 1;
            for (int i = 0; i < segments; i++)
            {
                Vector3 a = cam.WorldToScreenPoint(worldPoints[i]);
                Vector3 b = cam.WorldToScreenPoint(worldPoints[(i + 1) % n]);
                if (a.z < 0f || b.z < 0f) continue; // behind camera

                // Convert from bottom-left origin to IMGUI top-left origin.
                DrawScreenLine(new Vector2(a.x, Screen.height - a.y),
                               new Vector2(b.x, Screen.height - b.y), color);
            }
        }

        private static void DrawScreenLine(Vector2 a, Vector2 b, Color color)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 0.5f) return;

            var saved = GUI.matrix;
            GUIUtility.RotateAroundPivot(Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg, a);
            GUI.color = color;
            GUI.DrawTexture(new Rect(a.x, a.y - LineWidth * 0.5f, len, LineWidth), Texture2D.whiteTexture);
            GUI.matrix = saved;
        }

        // ---------------------------------------------------------------
        // Debug menu toggle (~)
        // ---------------------------------------------------------------
        private static DebugMenuController FindDebugMenu()
        {
            // Include inactive objects, skip prefabs/assets.
            return Resources.FindObjectsOfTypeAll<DebugMenuController>()
                .FirstOrDefault(c => c.gameObject.scene.IsValid());
        }

        private static bool IsDebugMenuVisible()
        {
            var ctrl = FindDebugMenu();
            if (ctrl == null)
                return false;

            var root = ctrl.gameObject;
            var container = root.transform.Find("Container");
            return root.activeSelf && (container == null || container.gameObject.activeSelf);
        }

        private void ToggleDebugMenu()
        {
            var ctrl = FindDebugMenu();
            if (ctrl == null)
            {
                Logger.LogWarning("DebugMenuController not found");
                return;
            }

            var root = ctrl.gameObject;                       // "DEBUG MENU"
            var container = root.transform.Find("Container");

            bool visible = root.activeSelf &&
                           (container == null || container.gameObject.activeSelf);
            bool show = !visible;

            root.SetActive(show);
            if (container != null)
                container.gameObject.SetActive(show);

            Cursor.visible = show;
            Cursor.lockState = show ? CursorLockMode.None : CursorLockMode.Locked;
        }
    }
}