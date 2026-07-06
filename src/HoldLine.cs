using System.Collections.Generic;
using UnityEngine;

// HOLD LINE — a SUSTAIN rhythm game on a 3-lane neon highway. Glowing NOTES flow toward you locked to a
// 128 BPM conductor. Short TAP notes you strike the instant they cross the bright HIT LINE; but the star
// of the game is the long HOLD ribbon: PRESS as its head reaches the line and KEEP HOLDING the whole
// glowing ribbon, then RELEASE right on its tail. While you hold, the ribbon BURNS — the lane pad flares,
// sparks fly on every beat, and a sustain meter ticks score up. Hold clean through (or release dead on the
// tail) to CLEAR it and climb a rising pentatonic melody; let go too early and the ribbon SNAPS (BROKEN,
// combo lost). Clean play chains a COMBO multiplier and, past a threshold, OVERDRIVE (2x + warm rush).
// Missed / broken notes drain health; empty => GAME OVER -> tap / R to play again. Endless difficulty ramp.
//
// This is the studio's SUSTAIN take on rhythm-tap, deliberately distinct from its four prior rhythm games:
// pulse-lanes (discrete 4-lane taps), drum-rush (taiko two-surface), vector-beat (directional flick) and
// beat-vault (one-button runner vault). Here the core verb is HOLD & RELEASE — press-timing AND
// release-timing of long held ribbons, with a legato synth that sustains while you hold. Nobody else does
// the burning-ribbon sustain.
//
// 100% code-generated for reliable WebGL with engine-code stripping disabled: NO Rigidbody / NO colliders.
// Everything is pure Transform + arithmetic timing (a press is judged by |songTime - arrival|, not physics).
// Notes are pooled so GC is flat and fps holds at 60. The default scene camera/light are stripped and
// rebuilt so we never double-light. Juice supplies strip-safe FX/BGM.
public class HoldLine : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__HoldLine");
        go.AddComponent<HoldLine>();
        DontDestroyOnLoad(go);
    }

    // ---- conductor / timing ----
    const float BPM = 128f;
    static readonly float BEAT = 60f / BPM;      // ~0.469s
    const float LEAD = 2.7f;                     // grace before the first note arrives
    const float APPROACH_TIME = 1.9f;            // travel time head -> hit line
    const float APPROACH_DIST = 30f;             // world distance in that time
    static readonly float NOTE_SPEED = APPROACH_DIST / APPROACH_TIME;   // ~15.8 u/s
    const float PERFECT_W = 0.09f;               // |dt| <= => PERFECT
    const float GOOD_W = 0.19f;                  // |dt| <= => GOOD (else nothing catchable)
    const float MISS_LATE = 0.22f;               // head passes this far unstruck => MISS
    const float REL_W = 0.16f;                   // release within this of the tail => clean release

    // ---- lanes ----
    const int   N = 3;
    const float LANE_DX = 2.35f;                 // lane spacing
    const float NOTE_W = 1.95f;                  // note bar width
    const float STRIKE_Z = 0f;
    const float DESPAWN_Z = -9f;
    static float LaneX(int l) => (l - 1) * LANE_DX;
    static readonly float LANE_HW = LANE_DX * 1.5f + NOTE_W * 0.5f;   // outer edge

    // ---- scoring / health ----
    const float HP_MAX = 100f;
    const float HP_MISS = 16f;
    const float HP_BROKEN = 11f;
    const float HP_WHIFF = 3.5f;
    const int   TAP_P = 140, TAP_G = 70;
    const int   HOLD_HEAD = 40;
    const int   HOLD_CLEAR = 130, HOLD_PERFECT_BONUS = 140;
    const float HOLD_RATE = 48f;                 // sustain points / sec
    const int   FEVER_COMBO = 14;
    const float MAX_DT = 0.04f;
    const float FOV = 56f;

    static readonly float[] PENTA = { 523.25f, 587.33f, 659.25f, 783.99f, 880f, 1046.5f, 1174.66f, 1318.5f, 1568f };
    static readonly Color[] LANE_COL = {
        new Color(0.25f, 0.62f, 1f),    // electric blue
        new Color(0.30f, 1f, 0.58f),    // spring green
        new Color(1f, 0.42f, 0.72f)     // hot pink
    };

    enum State { Play, Over }
    State state = State.Play;

    // ---------------------------------------------------------------- note entity
    class Note
    {
        public bool active;
        public int lane;
        public int type;            // 0 tap, 1 hold
        public float headArrival;   // songTime when head crosses the line
        public float dur;           // seconds (hold length), 0 for tap
        public float len;           // world length
        public bool judged;         // head resolved (tap done / hold caught or missed)
        public bool holding;        // currently held (hold only)
        public bool completed;      // hold cleared
        public bool broken;         // hold snapped
        public int beatTick;        // last beat index rewarded while holding
        public Transform tr, bar, head, glow;
        public Material barMat, headMat, glowMat;
    }
    readonly List<Note> notes = new List<Note>();
    readonly Stack<Note> pool = new Stack<Note>();

    // decorative scrollers
    Transform[] rungs; Material[] rungMats;
    Transform[] pylonsL, pylonsR; Material[] pylonMatL, pylonMatR;
    float rungSpan, pylonSpan;

    // scene refs
    Transform cam; Camera camComp;
    Transform laneRoot;
    Transform[] pad = new Transform[N]; Material[] padMat = new Material[N];
    Transform hitBar; Material hitBarMat;
    Light sun;
    TextMesh hudScore, hudBest, hudAcc, comboText, judgeText, banner, hint, dbg;
    Transform hpBarBG, hpBarFill, feverTint;
    Material hpFillMat, feverTintMat;

    // run state
    float songTime;
    int   nextBeat;
    int   lastLane = 1;
    int[] laneBusyUntil = new int[N];
    int   score, best; float holdScoreAccum;
    int   comboC, comboMax; float mult = 1f;
    float hp = HP_MAX;
    int   pCount, gCount, mCount;   // perfect / good / miss tallies (for ACC)
    bool  fever; float feverAmt;

    // input
    bool attract = true;
    bool[] realHeld = new bool[N];
    bool[] realPrev = new bool[N];
    bool[] padLit = new bool[N];
    bool  wakeSkip;

    // camera / hud
    Vector3 camVel; float halfH = 6f, halfW = 9f, hudScale = 1f;
    bool showDbg; float fps; float bannerTimer, overTimer, judgeTimer;
    System.Random rng = new System.Random(20260707);

    // ===================================================================== boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        foreach (var mr in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (mr.gameObject.name == "Cube" || mr.gameObject.name == "Sphere") Destroy(mr.gameObject);

        best = PlayerPrefs.GetInt("holdline_best", 0);

        BuildEnvironment();
        BuildCamera();
        BuildSky();
        laneRoot = new GameObject("Lane").transform;
        BuildLane();
        BuildScrollers();
        BuildHud();
        NewGame();
    }

    // ===================================================================== materials
    static Material Mat(Color c, float metallic, float smooth, float emi)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emi > 0f && m.HasProperty("_EmissionColor"))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", c * emi);
        }
        return m;
    }

    static Material MatUnlit(Color c)
    {
        var sh = Shader.Find("Sprites/Default");
        if (sh == null) sh = Shader.Find("Universal Render Pipeline/Lit");
        var m = new Material(sh) { color = c };
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        return m;
    }

    static void NoCollide(GameObject g) { var c = g.GetComponent<Collider>(); if (c) Destroy(c); }

    static void SetEmis(Material m, Color c, float emi)
    {
        if (m == null) return;
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_EmissionColor")) { m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", c * emi); }
    }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(0.9f, 0.95f, 1f);
        sun.intensity = 1.12f;
        sun.transform.rotation = Quaternion.Euler(50f, 14f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.24f, 0.30f, 0.55f);
        RenderSettings.ambientEquatorColor = new Color(0.14f, 0.16f, 0.32f);
        RenderSettings.ambientGroundColor  = new Color(0.03f, 0.04f, 0.09f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.05f, 0.06f, 0.14f);
        RenderSettings.fogStartDistance = 18f;
        RenderSettings.fogEndDistance = 48f;
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.04f, 0.05f, 0.11f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 220f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
        cam.position = new Vector3(0f, 4.6f, -8f);
        cam.LookAt(new Vector3(0f, 1.0f, 12f));
    }

    void BuildSky()
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(q); q.name = "Sky";
        var m = MatUnlit(Color.white); m.mainTexture = MakeSkyTex();
        q.GetComponent<Renderer>().sharedMaterial = m;
        q.transform.SetParent(cam, false);
        q.transform.localPosition = new Vector3(0f, 0f, 150f);
        q.transform.localScale = new Vector3(500f, 320f, 1f);
    }

    static Texture2D MakeSkyTex()
    {
        int W = 64, Hh = 256;
        var t = new Texture2D(W, Hh, TextureFormat.RGBA32, false);
        var top = new Color(0.02f, 0.03f, 0.10f);
        var mid = new Color(0.06f, 0.06f, 0.22f);
        var hor = new Color(0.20f, 0.09f, 0.34f);
        for (int y = 0; y < Hh; y++)
        {
            float f = y / (float)(Hh - 1);
            Color c = f < 0.42f ? Color.Lerp(hor, mid, f / 0.42f) : Color.Lerp(mid, top, (f - 0.42f) / 0.58f);
            for (int x = 0; x < W; x++) t.SetPixel(x, y, c);
        }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        return t;
    }

    static Texture2D _discTex;
    static Texture2D DiscTex()
    {
        if (_discTex != null) return _discTex;
        int S = 96; var t = new Texture2D(S, S, TextureFormat.RGBA32, false);
        Vector2 c = new Vector2(S * 0.5f, S * 0.5f);
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c) / (S * 0.5f);
                float a = Mathf.Clamp01(1f - d); a *= a;
                t.SetPixel(x, y, new Color(1f, 1f, 1f, a));
            }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        _discTex = t; return t;
    }

    static Texture2D _ringTex;
    static Texture2D RingTex()
    {
        if (_ringTex != null) return _ringTex;
        int S = 96; var t = new Texture2D(S, S, TextureFormat.RGBA32, false);
        Vector2 c = new Vector2(S * 0.5f, S * 0.5f);
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c) / (S * 0.5f);
                float ring = Mathf.Exp(-((d - 0.80f) * (d - 0.80f)) / 0.010f);
                t.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(ring)));
            }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        _ringTex = t; return t;
    }

    // ===================================================================== lane geometry
    void BuildLane()
    {
        var f = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(f);
        f.name = "LaneFloor";
        f.transform.SetParent(laneRoot, false);
        f.transform.localScale = new Vector3(LANE_HW * 2f + 0.6f, 0.5f, 240f);
        f.transform.localPosition = new Vector3(0f, -0.25f, 100f);
        f.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.06f, 0.09f, 0.18f), 0.15f, 0.45f, 0f);

        // lane divider lines (glowing) between and around lanes
        var divMat = Mat(new Color(0.35f, 0.55f, 0.9f), 0.3f, 0.7f, 1.1f);
        for (int i = 0; i <= N; i++)
        {
            float x = -LANE_HW + i * (LANE_HW * 2f / N);
            var r = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(r);
            r.transform.SetParent(laneRoot, false);
            r.transform.localScale = new Vector3(0.09f, 0.28f, 240f);
            r.transform.localPosition = new Vector3(x, 0.02f, 100f);
            r.GetComponent<Renderer>().sharedMaterial = divMat;
        }

        // bright hit line across all lanes
        var hb = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(hb);
        hb.name = "HitBar";
        hb.transform.SetParent(laneRoot, false);
        hb.transform.localScale = new Vector3(LANE_HW * 2f + 0.3f, 0.14f, 0.34f);
        hb.transform.localPosition = new Vector3(0f, 0.12f, STRIKE_Z);
        hitBarMat = Mat(new Color(1f, 1f, 1f), 0.2f, 0.8f, 2.2f);
        hb.GetComponent<Renderer>().sharedMaterial = hitBarMat;
        hitBar = hb.transform;

        // per-lane hit pads (flare when held)
        for (int l = 0; l < N; l++)
        {
            var p = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(p);
            p.name = "Pad" + l;
            p.transform.SetParent(laneRoot, false);
            p.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            p.transform.localScale = new Vector3(NOTE_W, 2.0f, 1f);
            p.transform.localPosition = new Vector3(LaneX(l), 0.03f, STRIKE_Z);
            padMat[l] = MatUnlit(new Color(LANE_COL[l].r, LANE_COL[l].g, LANE_COL[l].b, 0.22f));
            padMat[l].mainTexture = DiscTex();
            p.GetComponent<Renderer>().sharedMaterial = padMat[l];
            pad[l] = p.transform;
        }
    }

    void BuildScrollers()
    {
        float gap = BEAT * NOTE_SPEED;
        int n = Mathf.CeilToInt((APPROACH_DIST + 8f) / gap) + 2;
        rungSpan = n * gap;
        rungs = new Transform[n]; rungMats = new Material[n];
        for (int i = 0; i < n; i++)
        {
            var q = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(q);
            q.name = "Rung";
            q.transform.SetParent(laneRoot, false);
            q.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            q.transform.localScale = new Vector3(LANE_HW * 2f, 0.14f, 1f);
            rungMats[i] = MatUnlit(new Color(0.25f, 0.5f, 0.9f, 0.42f));
            q.GetComponent<Renderer>().sharedMaterial = rungMats[i];
            rungs[i] = q.transform;
        }

        float pgap = 4.7f;
        int pn = Mathf.CeilToInt((APPROACH_DIST + 10f) / pgap) + 2;
        pylonSpan = pn * pgap;
        pylonsL = new Transform[pn]; pylonsR = new Transform[pn];
        pylonMatL = new Material[pn]; pylonMatR = new Material[pn];
        for (int i = 0; i < pn; i++)
        {
            pylonsL[i] = MakePylon(out pylonMatL[i]);
            pylonsR[i] = MakePylon(out pylonMatR[i]);
        }
    }

    Transform MakePylon(out Material mat)
    {
        var p = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(p);
        p.name = "Pylon";
        p.transform.SetParent(laneRoot, false);
        p.transform.localScale = new Vector3(0.22f, 2.8f, 0.22f);
        mat = Mat(new Color(0.7f, 0.35f, 0.95f), 0.3f, 0.6f, 1.5f);
        p.GetComponent<Renderer>().sharedMaterial = mat;
        return p.transform;
    }

    // ===================================================================== notes (pooled)
    Note NewNoteObj()
    {
        var nt = new Note();
        var root = new GameObject("Note").transform;
        root.SetParent(laneRoot, false);
        nt.tr = root;

        var bar = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(bar);
        bar.transform.SetParent(root, false);
        nt.barMat = Mat(Color.white, 0.3f, 0.6f, 1.5f);
        bar.GetComponent<Renderer>().sharedMaterial = nt.barMat;
        nt.bar = bar.transform;

        var head = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(head);
        head.transform.SetParent(root, false);
        head.transform.localScale = new Vector3(NOTE_W, 0.5f, 0.36f);
        head.transform.localPosition = new Vector3(0f, 0.34f, 0f);
        nt.headMat = Mat(Color.white, 0.3f, 0.85f, 2.4f);
        head.GetComponent<Renderer>().sharedMaterial = nt.headMat;
        nt.head = head.transform;

        var glow = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(glow);
        glow.transform.SetParent(root, false);
        glow.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        glow.transform.localPosition = new Vector3(0f, 0.015f, 0f);
        nt.glowMat = MatUnlit(new Color(1f, 1f, 1f, 0.5f)); nt.glowMat.mainTexture = DiscTex();
        glow.GetComponent<Renderer>().sharedMaterial = nt.glowMat;
        nt.glow = glow.transform;

        return nt;
    }

    Note Spawn(int lane, int type, float headArrival, float dur)
    {
        Note nt = pool.Count > 0 ? pool.Pop() : NewNoteObj();
        nt.active = true; nt.lane = lane; nt.type = type; nt.headArrival = headArrival; nt.dur = dur;
        nt.judged = false; nt.holding = false; nt.completed = false; nt.broken = false; nt.beatTick = -1;
        nt.len = type == 1 ? dur * NOTE_SPEED : 0.7f;

        if (type == 1)
        {
            nt.bar.localScale = new Vector3(NOTE_W, 0.34f, Mathf.Max(0.4f, nt.len - 0.25f));
            nt.bar.localPosition = new Vector3(0f, 0.28f, nt.len * 0.5f);
            nt.glow.localScale = new Vector3(NOTE_W * 1.08f, nt.len, 1f);
            nt.glow.localPosition = new Vector3(0f, 0.015f, nt.len * 0.5f);
        }
        else
        {
            nt.bar.localScale = new Vector3(NOTE_W, 0.42f, 0.7f);
            nt.bar.localPosition = new Vector3(0f, 0.30f, 0f);
            nt.glow.localScale = new Vector3(NOTE_W * 1.08f, 1.1f, 1f);
            nt.glow.localPosition = new Vector3(0f, 0.015f, 0f);
        }

        Color c = LANE_COL[lane];
        PaintNote(nt, c, type == 1 ? 1.5f : 1.7f, 0.5f);

        nt.tr.gameObject.SetActive(true);
        float z = (headArrival - songTime) * NOTE_SPEED;
        nt.tr.localPosition = new Vector3(LaneX(lane), 0f, z);
        notes.Add(nt);
        return nt;
    }

    void PaintNote(Note nt, Color c, float barEmi, float glowA)
    {
        SetEmis(nt.barMat, c, barEmi);
        SetEmis(nt.headMat, Color.Lerp(c, Color.white, 0.4f), barEmi + 0.9f);
        nt.glowMat.color = new Color(c.r, c.g, c.b, glowA);
    }

    void Recycle(Note nt)
    {
        nt.active = false;
        nt.tr.gameObject.SetActive(false);
        pool.Push(nt);
    }

    // ===================================================================== HUD
    void BuildHud()
    {
        hudScore = MakeText(TextAnchor.UpperLeft, 34, Color.white);
        hudBest  = MakeText(TextAnchor.UpperRight, 24, new Color(0.7f, 0.85f, 1f));
        hudAcc   = MakeText(TextAnchor.UpperRight, 22, new Color(0.6f, 0.95f, 0.85f));
        comboText = MakeText(TextAnchor.MiddleCenter, 40, new Color(0.5f, 0.95f, 1f));
        judgeText = MakeText(TextAnchor.MiddleCenter, 34, Color.white);
        judgeText.gameObject.SetActive(false);
        banner   = MakeText(TextAnchor.MiddleCenter, 46, Color.white);
        hint     = MakeText(TextAnchor.LowerCenter, 22, new Color(0.82f, 0.9f, 1f));
        dbg      = MakeText(TextAnchor.UpperLeft, 16, new Color(0.6f, 1f, 0.7f));
        dbg.gameObject.SetActive(false);

        hpBarBG = MakeQuad(new Color(0.1f, 0.12f, 0.2f, 0.85f));
        hpFillMat = MatUnlit(new Color(0.3f, 0.95f, 1f, 0.95f));
        var fill = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(fill);
        fill.name = "HpFill";
        fill.GetComponent<Renderer>().sharedMaterial = hpFillMat;
        fill.transform.SetParent(cam, false);
        hpBarFill = fill.transform;

        var ft = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(ft);
        ft.name = "FeverTint";
        feverTint = ft.transform;
        feverTint.SetParent(cam, false);
        feverTint.localPosition = new Vector3(0f, 0f, 6.2f);
        feverTint.localScale = new Vector3(46f, 30f, 1f);
        feverTintMat = MatUnlit(new Color(1f, 0.6f, 0.2f, 0f));
        ft.GetComponent<Renderer>().sharedMaterial = feverTintMat;
    }

    TextMesh MakeText(TextAnchor anchor, int size, Color col)
    {
        var go = new GameObject("T_" + anchor + "_" + size);
        go.transform.SetParent(cam, false);
        var tm = go.AddComponent<TextMesh>();
        tm.anchor = anchor; tm.alignment = TextAlignment.Center;
        tm.fontSize = size; tm.characterSize = 0.02f; tm.color = col;
        tm.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (tm.font == null) tm.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
        var mr = go.GetComponent<MeshRenderer>();
        mr.sharedMaterial = tm.font != null ? tm.font.material : mr.sharedMaterial;
        return tm;
    }

    Transform MakeQuad(Color c)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(q);
        q.GetComponent<Renderer>().sharedMaterial = MatUnlit(c);
        q.transform.SetParent(cam, false);
        return q.transform;
    }

    // ===================================================================== game flow
    void NewGame()
    {
        for (int i = notes.Count - 1; i >= 0; i--) Recycle(notes[i]);
        notes.Clear();

        songTime = 0f; nextBeat = 0; lastLane = 1; holdScoreAccum = 0f;
        for (int i = 0; i < N; i++) laneBusyUntil[i] = 0;
        score = 0; comboC = 0; comboMax = 0; mult = 1f;
        hp = HP_MAX; pCount = gCount = mCount = 0;
        fever = false; feverAmt = 0f;
        state = State.Play;
        bannerTimer = 0f; overTimer = 0f; judgeTimer = 0f;
        rng = new System.Random(9173 + TickSeed());
    }

    int TickSeed() => (score * 131 + Mathf.RoundToInt(Time.realtimeSinceStartup * 1000f)) & 0x7fffff;
    int Level() => 1 + Mathf.FloorToInt(songTime / 16f);

    // schedule notes whose spawn window has arrived
    void ScheduleNotes()
    {
        while (true)
        {
            float arrival = LEAD + nextBeat * BEAT;
            if (songTime < arrival - APPROACH_TIME) break;

            int lv = Level();
            int b = nextBeat;
            float density = Mathf.Lerp(0.62f, 0.95f, Mathf.Clamp01((lv - 1) / 6f));
            bool placed = false;

            if (rng.NextDouble() < density)
                placed = PlaceOne(b, arrival, lv);

            // keep the rhythm readable: force a tap on an even beat if nothing landed
            if (!placed && (b % 2 == 0))
            {
                int lane = FreeLane(b);
                if (lane >= 0) { Spawn(lane, 0, arrival, 0f); laneBusyUntil[lane] = b + 1; lastLane = lane; }
            }

            // occasional simultaneous accent tap at higher levels
            if (placed && lv >= 3 && rng.NextDouble() < 0.18)
            {
                int lane2 = FreeLane(b);
                if (lane2 >= 0) { Spawn(lane2, 0, arrival, 0f); laneBusyUntil[lane2] = b + 1; }
            }

            nextBeat++;
        }
    }

    bool PlaceOne(int b, float arrival, int lv)
    {
        // pick a lane, wandering by +-1 for musicality, that is free
        int lane = lastLane;
        double r = rng.NextDouble();
        if (r < 0.4) lane = Mathf.Clamp(lastLane + (rng.NextDouble() < 0.5 ? -1 : 1), 0, N - 1);
        else if (r < 0.55) lane = rng.Next(N);
        if (b < laneBusyUntil[lane]) lane = FreeLane(b);
        if (lane < 0) return false;

        float holdChance = Mathf.Lerp(0.55f, 0.72f, Mathf.Clamp01((lv - 1) / 5f));
        if (rng.NextDouble() < holdChance)
        {
            // hold: 1..3 beats, longer allowed as levels rise
            int maxBeats = lv >= 4 ? 3 : 2;
            int durBeats = 1 + rng.Next(maxBeats);
            Spawn(lane, 1, arrival, durBeats * BEAT);
            laneBusyUntil[lane] = b + durBeats + 1;
        }
        else
        {
            Spawn(lane, 0, arrival, 0f);
            laneBusyUntil[lane] = b + 1;
        }
        lastLane = lane;
        return true;
    }

    int FreeLane(int b)
    {
        // prefer a random free lane
        int start = rng.Next(N);
        for (int i = 0; i < N; i++)
        {
            int l = (start + i) % N;
            if (b >= laneBusyUntil[l]) return l;
        }
        return -1;
    }

    // ---------------------------------------------------------------- input -> judgment
    void OnPress(int l)
    {
        Note best = null; float bestAbs = 999f;
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (!n.active || n.lane != l) continue;
            if (n.type == 0 && n.judged) continue;
            if (n.type == 1 && (n.judged || n.holding)) continue;
            float adt = Mathf.Abs(n.headArrival - songTime);
            if (adt < bestAbs) { bestAbs = adt; best = n; }
        }

        if (best != null && bestAbs <= GOOD_W)
        {
            bool perfect = bestAbs <= PERFECT_W;
            if (best.type == 0) JudgeTap(best, perfect);
            else CatchHold(best, perfect);
        }
        else Whiff(l);
    }

    void OnRelease(int l)
    {
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (!n.active || n.type != 1 || n.lane != l || !n.holding || n.completed) continue;
            float d = TailArrival(n) - songTime;      // tail still ahead
            if (d <= REL_W) CompleteHold(n, true);
            else BreakHold(n);
            return;
        }
    }

    static float TailArrival(Note n) => n.headArrival + n.dur;

    void RecomputeMult()
    {
        mult = Mathf.Clamp(1f + comboC * 0.15f, 1f, 9f);
        if (!fever && comboC >= FEVER_COMBO) fever = true;
    }

    void ScaleStep()
    {
        int step = Mathf.Clamp((comboC - 1) % PENTA.Length, 0, PENTA.Length - 1);
        Juice.Blip(PENTA[step], 0.09f, 0.46f);
    }

    void JudgeTap(Note n, bool perfect)
    {
        n.judged = true;
        comboC++; comboMax = Mathf.Max(comboMax, comboC); RecomputeMult();
        int gain = Mathf.RoundToInt((perfect ? TAP_P : TAP_G) * mult) * (fever ? 2 : 1);
        score += gain;
        if (perfect) pCount++; else gCount++;
        hp = Mathf.Min(HP_MAX, hp + (perfect ? 1.4f : 0.6f));
        ScaleStep();
        Color c = perfect ? new Color(1f, 1f, 0.7f) : LANE_COL[n.lane];
        PaintNote(n, c, 2.6f, 0.8f);
        Juice.Pop(n.tr.position + Vector3.up * 0.5f, c, perfect ? 9 : 6);
        if (perfect) Juice.Shake(0.1f);
        FlashPad(n.lane);
        ShowJudge(perfect ? "PERFECT" : "GOOD", perfect ? new Color(1f, 0.95f, 0.5f) : new Color(0.7f, 0.95f, 1f));
    }

    void CatchHold(Note n, bool perfect)
    {
        n.judged = true; n.holding = true; n.beatTick = 0;
        int gain = Mathf.RoundToInt(HOLD_HEAD * mult) * (fever ? 2 : 1);
        score += gain;
        if (perfect) pCount++; else gCount++;
        Color c = new Color(1f, 1f, 0.85f);
        PaintNote(n, c, 3.0f, 0.95f);
        Juice.Pop(n.tr.position + Vector3.up * 0.5f, LANE_COL[n.lane], 6);
        Juice.Blip(PENTA[Mathf.Clamp(comboC % PENTA.Length, 0, PENTA.Length - 1)], 0.07f, 0.4f);
        FlashPad(n.lane);
        ShowJudge("HOLD!", new Color(1f, 0.95f, 0.6f));
    }

    void CompleteHold(Note n, bool cleanRelease)
    {
        if (n.completed) return;
        n.completed = true; n.holding = false;
        comboC++; comboMax = Mathf.Max(comboMax, comboC); RecomputeMult();
        int gain = Mathf.RoundToInt((HOLD_CLEAR + (cleanRelease ? HOLD_PERFECT_BONUS : 0)) * mult) * (fever ? 2 : 1);
        score += gain;
        if (cleanRelease) pCount++; else gCount++;
        hp = Mathf.Min(HP_MAX, hp + 2.2f);
        ScaleStep();
        Color c = cleanRelease ? new Color(0.6f, 1f, 0.75f) : LANE_COL[n.lane];
        PaintNote(n, c, 3.0f, 1f);
        Vector3 fx = new Vector3(LaneX(n.lane), 0.6f, STRIKE_Z);
        Juice.Pop(fx, c, cleanRelease ? 12 : 8);
        Juice.Shake(cleanRelease ? 0.16f : 0.08f);
        FlashPad(n.lane);
        ShowJudge(cleanRelease ? "PERFECT!" : "CLEAR", cleanRelease ? new Color(0.6f, 1f, 0.75f) : new Color(0.7f, 0.95f, 1f));
    }

    void BreakHold(Note n)
    {
        n.judged = true; n.holding = false; n.broken = true;
        comboC = 0; mult = 1f; fever = false;
        hp = Mathf.Max(0f, hp - HP_BROKEN);
        PaintNote(n, new Color(0.4f, 0.4f, 0.45f), 0.4f, 0.2f);
        Juice.Blip(130f, 0.14f, 0.4f); Juice.Shake(0.2f);
        ShowJudge("BROKEN", new Color(1f, 0.5f, 0.4f));
        if (hp <= 0f) Die();
    }

    void Whiff(int l)
    {
        comboC = 0; mult = 1f; fever = false;
        hp = Mathf.Max(0f, hp - HP_WHIFF);
        Juice.Blip(120f, 0.09f, 0.32f);
        ShowJudge("MISS!", new Color(1f, 0.55f, 0.4f));
        FlashPad(l);
        if (hp <= 0f) Die();
    }

    void MissNote(Note n)
    {
        n.judged = true; mCount++;
        comboC = 0; mult = 1f; fever = false;
        hp = Mathf.Max(0f, hp - HP_MISS);
        PaintNote(n, new Color(1f, 0.25f, 0.22f), 1.2f, 0.3f);
        Juice.Hit(); Juice.Shake(0.28f);
        Juice.Pop(n.tr.position + Vector3.up * 0.5f, new Color(1f, 0.3f, 0.2f), 10);
        ShowJudge("MISS", new Color(1f, 0.4f, 0.3f));
        if (hp <= 0f) Die();
    }

    void Die()
    {
        if (state == State.Over) return;
        state = State.Over;
        overTimer = 0f;
        // release any active holds
        for (int i = 0; i < notes.Count; i++) if (notes[i].holding) notes[i].holding = false;
        if (score > best) { best = score; PlayerPrefs.SetInt("holdline_best", best); PlayerPrefs.Save(); }
        ShowBanner("GAME OVER");
        Juice.Lose();
    }

    void ShowBanner(string s) { banner.text = s; bannerTimer = 1.1f; }
    void ShowJudge(string s, Color c) { judgeText.text = s; judgeText.color = c; judgeTimer = 0.4f; }
    void FlashPad(int l) { if (l >= 0 && l < N) padFlash[l] = 1f; }
    float[] padFlash = new float[N];

    // ===================================================================== update
    void Update()
    {
        float dt = Mathf.Min(Time.deltaTime, MAX_DT);
        fps = Mathf.Lerp(fps, 1f / Mathf.Max(1e-4f, Time.deltaTime), 0.1f);

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        ReadInput(out bool realDown, out bool restartKey);

        if (state == State.Over)
        {
            overTimer += dt;
            if (attract) { if (overTimer > 1.9f) NewGame(); }
            else if (realDown || restartKey) NewGame();
        }
        else
        {
            if (attract && realDown) { attract = false; wakeSkip = true; }

            songTime += dt;
            ScheduleNotes();

            if (attract) AutoPlay();
            else if (!wakeSkip) ProcessInputEdges();

            UpdateHolds(dt);
            AdvanceNotes(dt);
        }

        for (int i = 0; i < N; i++) realPrev[i] = realHeld[i];
        wakeSkip = false;
        UpdateVisualsAndHud(dt);
    }

    int LaneFromX(float sx)
    {
        if (Screen.width <= 0) return 1;
        int l = (int)(Mathf.Clamp01(sx / Screen.width) * N);
        return Mathf.Clamp(l, 0, N - 1);
    }

    void ReadInput(out bool realDown, out bool restartKey)
    {
        for (int i = 0; i < N; i++) realHeld[i] = false;

        if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.LeftArrow) || Input.GetKey(KeyCode.Alpha1)) realHeld[0] = true;
        if (Input.GetKey(KeyCode.F) || Input.GetKey(KeyCode.DownArrow) || Input.GetKey(KeyCode.Alpha2) || Input.GetKey(KeyCode.Space)) realHeld[1] = true;
        if (Input.GetKey(KeyCode.J) || Input.GetKey(KeyCode.K) || Input.GetKey(KeyCode.RightArrow) || Input.GetKey(KeyCode.Alpha3)) realHeld[2] = true;

        if (Input.GetMouseButton(0)) realHeld[LaneFromX(Input.mousePosition.x)] = true;

        for (int i = 0; i < Input.touchCount; i++)
        {
            var t = Input.GetTouch(i);
            if (t.phase != TouchPhase.Ended && t.phase != TouchPhase.Canceled)
                realHeld[LaneFromX(t.position.x)] = true;
        }

        realDown = false;
        for (int i = 0; i < N; i++) if (realHeld[i] && !realPrev[i]) realDown = true;
        restartKey = Input.GetKeyDown(KeyCode.R) || Input.GetKeyDown(KeyCode.Return);
    }

    void ProcessInputEdges()
    {
        for (int l = 0; l < N; l++)
        {
            bool press = realHeld[l] && !realPrev[l];
            bool rel = !realHeld[l] && realPrev[l];
            if (press) OnPress(l);
            if (rel) OnRelease(l);
        }
    }

    // autopilot: catch heads on time, hold ribbons, release cleanly on the tail
    void AutoPlay()
    {
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (!n.active) continue;
            if (n.type == 0)
            {
                if (!n.judged && n.headArrival - songTime <= 0f) JudgeTap(n, true);
            }
            else
            {
                if (!n.holding && !n.completed && !n.judged && n.headArrival - songTime <= 0f)
                    CatchHold(n, true);
                if (n.holding && !n.completed && songTime >= TailArrival(n) - 0.05f)
                    CompleteHold(n, true);
            }
        }
    }

    void UpdateHolds(float dt)
    {
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (!n.active || n.type != 1 || !n.holding || n.completed) continue;

            holdScoreAccum += HOLD_RATE * dt * mult * (fever ? 2f : 1f);
            while (holdScoreAccum >= 1f) { score++; holdScoreAccum -= 1f; }

            int bi = Mathf.FloorToInt((songTime - n.headArrival) / BEAT);
            if (bi > n.beatTick)
            {
                n.beatTick = bi;
                Juice.Pop(new Vector3(LaneX(n.lane), 0.5f, STRIKE_Z), LANE_COL[n.lane], 3);
            }

            // auto-complete if held all the way through the tail
            if (songTime >= TailArrival(n)) CompleteHold(n, false);
        }
    }

    void AdvanceNotes(float dt)
    {
        for (int i = notes.Count - 1; i >= 0; i--)
        {
            var n = notes[i];
            float z = (n.headArrival - songTime) * NOTE_SPEED;
            n.tr.localPosition = new Vector3(LaneX(n.lane), 0f, z);

            // miss: head passed the line unstruck (never caught / never tapped)
            if (!n.judged && songTime > n.headArrival + MISS_LATE) MissNote(n);

            float tailZ = z + (n.type == 1 ? n.len : 0f);
            if (tailZ < DESPAWN_Z) { notes.RemoveAt(i); Recycle(n); }
        }
    }

    // ===================================================================== visuals + hud
    void UpdateVisualsAndHud(float dt)
    {
        feverAmt = Mathf.Lerp(feverAmt, fever ? 1f : 0f, dt * 4f);

        // pad lit state
        for (int i = 0; i < N; i++) padLit[i] = false;
        if (attract)
        {
            for (int i = 0; i < notes.Count; i++) if (notes[i].holding) padLit[notes[i].lane] = true;
        }
        else
        {
            for (int i = 0; i < N; i++) padLit[i] = realHeld[i];
        }

        // beat pulse
        float beatPhase = state == State.Play ? Mathf.Repeat((songTime - LEAD) / BEAT, 1f) : Mathf.Repeat(Time.time / BEAT, 1f);
        float pulse = Mathf.Exp(-beatPhase * 5f);

        // hit bar glow
        if (hitBarMat != null)
        {
            Color hb = fever ? new Color(1f, 0.8f, 0.4f) : new Color(0.8f, 0.92f, 1f);
            SetEmis(hitBarMat, hb, 1.8f + pulse * 1.6f);
        }

        // pads
        for (int l = 0; l < N; l++)
        {
            padFlash[l] = Mathf.Lerp(padFlash[l], 0f, dt * 7f);
            float lit = padLit[l] ? 1f : 0f;
            float a = 0.18f + pulse * 0.12f + lit * 0.4f + padFlash[l] * 0.5f;
            Color c = LANE_COL[l];
            padMat[l].color = new Color(c.r, c.g, c.b, Mathf.Clamp01(a));
            float s = 1f + lit * 0.14f + padFlash[l] * 0.2f;
            pad[l].localScale = new Vector3(NOTE_W * s, 2.0f * s, 1f);
        }

        // note ribbon shimmer while held
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (n.type == 1 && n.holding && !n.completed)
            {
                float sh = 2.6f + 1.2f * Mathf.Sin(Time.time * 22f);
                SetEmis(n.barMat, new Color(1f, 1f, 0.9f), sh);
            }
        }

        ScrollDecor();

        if (judgeTimer > 0f) judgeTimer -= dt;
        if (feverTintMat != null) feverTintMat.color = new Color(1f, 0.6f, 0.2f, feverAmt * 0.1f);

        FrameCamera(dt);
        LayoutHud();
    }

    void ScrollDecor()
    {
        float scroll = songTime * NOTE_SPEED;
        float gap = BEAT * NOTE_SPEED;
        for (int i = 0; i < rungs.Length; i++)
        {
            float z = Mod(i * gap - scroll, rungSpan);
            float zz = DESPAWN_Z + z;
            rungs[i].localPosition = new Vector3(0f, 0.012f, zz);
            float near = Mathf.Clamp01(1f - Mathf.Abs(zz - STRIKE_Z) / 2.5f);
            Color bc = fever ? new Color(1f, 0.8f, 0.4f) : new Color(0.3f, 0.55f, 0.95f);
            rungMats[i].color = new Color(bc.r, bc.g, bc.b, 0.22f + near * 0.5f);
        }
        float pgap = 4.7f;
        for (int i = 0; i < pylonsL.Length; i++)
        {
            float z = Mod(i * pgap - scroll, pylonSpan);
            float zz = DESPAWN_Z + z;
            pylonsL[i].localPosition = new Vector3(-LANE_HW - 0.7f, 1.3f, zz);
            pylonsR[i].localPosition = new Vector3(LANE_HW + 0.7f, 1.3f, zz);
        }
    }

    static float Mod(float a, float m) { float r = a % m; return r < 0f ? r + m : r; }

    void FrameCamera(float dt)
    {
        float aspect = (Screen.height > 0) ? (float)Screen.width / Screen.height : 1.6f;
        float port = Mathf.Clamp01((1.2f - aspect) / 0.8f);   // 0 wide, 1 tall
        float back = Mathf.Lerp(8f, 10.6f, port);
        float up   = Mathf.Lerp(4.6f, 5.8f, port);
        camComp.fieldOfView = Mathf.Lerp(56f, 68f, port);

        Vector3 target = new Vector3(0f, up, -back);
        cam.localPosition = Vector3.SmoothDamp(cam.localPosition, target, ref camVel, 0.2f, 200f, dt);
        cam.LookAt(new Vector3(0f, 1.0f, 12f));

        RenderSettings.fogStartDistance = 17f;
        RenderSettings.fogEndDistance = Mathf.Lerp(48f, 42f, port);

        float vHalf = camComp.fieldOfView * 0.5f * Mathf.Deg2Rad;
        float hz = 6.2f;
        halfH = Mathf.Tan(vHalf) * hz;
        halfW = halfH * aspect;
        hudScale = Mathf.Clamp(halfH / 5.4f, 0.85f, 1.3f);
    }

    void LayoutHud()
    {
        float pad = 0.5f * hudScale;
        bool portrait = halfW < halfH;

        Place(hudScore, new Vector3(-halfW + pad, halfH - pad, 6.2f), 34);
        Place(hudBest,  new Vector3(halfW - pad, halfH - pad, 6.2f), 24);
        Place(hudAcc,   new Vector3(halfW - pad, halfH - pad * 2.1f, 6.2f), 22);
        Place(comboText, new Vector3(0f, halfH * 0.42f, 6.2f), portrait ? 34 : 40);
        Place(judgeText, new Vector3(0f, -halfH * 0.14f, 6.15f), portrait ? 30 : 34);
        Place(banner, new Vector3(0f, halfH * 0.06f, 6.1f), 46);
        Place(hint, new Vector3(0f, -halfH + pad * 1.1f, 6.2f), 22);
        Place(dbg, new Vector3(-halfW + pad, halfH - pad * 3.4f, 6.0f), 16);

        hudScore.text = "SCORE " + score;
        hudBest.text = "BEST " + best;
        int total = pCount + gCount + mCount;
        float acc = total > 0 ? (pCount * 100f + gCount * 60f) / (total * 100f) * 100f : 100f;
        hudAcc.text = "ACC " + acc.ToString("0.0") + "%";

        if (state == State.Play && comboC >= 3)
        {
            comboText.text = "COMBO " + comboC + "   x" + mult.ToString("0.0") + (fever ? "   OVERDRIVE!" : "");
            comboText.color = fever ? new Color(1f, 0.85f, 0.35f) : new Color(0.5f, 0.95f, 1f);
            comboText.gameObject.SetActive(true);
        }
        else comboText.gameObject.SetActive(false);

        judgeText.gameObject.SetActive(judgeTimer > 0f && state == State.Play);

        if (bannerTimer > 0f) { bannerTimer -= Time.deltaTime; banner.gameObject.SetActive(true); }
        else if (state != State.Over) banner.gameObject.SetActive(false);

        if (state == State.Over)
        {
            banner.gameObject.SetActive(true);
            banner.text = portrait ? ("GAME OVER\nSCORE " + score + "\nBEST " + best + "\nTAP / R")
                                   : ("GAME OVER   SCORE " + score + "   BEST " + best + "   (TAP / R)");
            banner.fontSize = portrait ? 32 : 42;
            hint.gameObject.SetActive(false);
        }
        else
        {
            banner.fontSize = 46;
            hint.gameObject.SetActive(true);
            hint.text = attract ? "DEMO — tap / press a key to play"
                                : (portrait ? "TAP short notes • HOLD ribbons, release on the tail"
                                            : "TAP short notes on the line • HOLD the ribbon down and RELEASE on its tail (D/F/J • 3 lane columns)");
        }

        // HP bar (full-width top strip)
        float barW = halfW * 1.5f;
        float barH = 0.26f * hudScale;
        float barY = halfH - pad * 2.9f;
        if (hpBarBG != null)
        {
            hpBarBG.localPosition = new Vector3(0f, barY, 6.15f);
            hpBarBG.localScale = new Vector3(barW + 0.14f, barH + 0.1f, 1f);
        }
        if (hpBarFill != null)
        {
            float f = Mathf.Clamp01(hp / HP_MAX);
            hpBarFill.localScale = new Vector3(Mathf.Max(0.001f, barW * f), barH, 1f);
            hpBarFill.localPosition = new Vector3(-barW * 0.5f + barW * f * 0.5f, barY, 6.14f);
            Color low = new Color(1f, 0.3f, 0.25f), ok = new Color(0.3f, 0.95f, 1f);
            hpFillMat.color = Color.Lerp(low, ok, Mathf.Clamp01((hp - 20f) / 40f));
        }

        if (showDbg)
        {
            dbg.text = string.Format(
                "fps {0:0}  state {1}  attract {2}\nsongT {3:0.0}  lv {4}  nextBeat {5}\nnotes {6}  pool {7}\ncombo {8}  mult {9:0.0}  fever {10}\nhp {11:0.0}  P {12} G {13} M {14}  acc {15:0.0}\nheld {16}{17}{18}",
                fps, state, attract, songTime, Level(), nextBeat, notes.Count, pool.Count,
                comboC, mult, fever, hp, pCount, gCount, mCount, (total > 0 ? acc : 100f),
                realHeld[0] ? "1" : "0", realHeld[1] ? "1" : "0", realHeld[2] ? "1" : "0");
        }
    }

    void Place(TextMesh t, Vector3 lp, int size)
    {
        t.transform.localPosition = lp;
        t.transform.localRotation = Quaternion.identity;
        t.fontSize = size;
        t.characterSize = 0.026f * hudScale;
    }
}
