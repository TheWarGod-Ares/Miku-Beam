using System;
using System.Collections;
using System.IO;
using System.Reflection;
using BlackMagicAPI.Modules.Spells;
using BlackMagicAPI.Network;
using FishNet;
using UnityEngine;
using UnityEngine.Networking;

namespace MikuBeam
{
    public class MikuBeamLogic : SpellLogic
    {
        private const float BEAM_DELAY         = 10.0f;  // seconds into song before beam fires
        private const float BEAM_DURATION      = 9.0f;   // seconds the beam is active
        private const float BEAM_RANGE         = 80f;    // max metres the beam reaches
        private const float EYE_HEIGHT         = 1.5f;   // vertical offset from feet to eye
        private const float LIGHTNING_INTERVAL = 0.8f;   // seconds between lightning strikes at endpoint

        // ── SERVER: start cooldown, start lightning loop ───────────────────────
        public override bool CastSpell(
            PlayerMovement caster,
            PageController page,
            Vector3        spawnPos,
            Vector3        viewDirectionVector,
            int            castingLevel)
        {
            StartCoroutine(FireLightningLoop(caster, viewDirectionVector.normalized));
            return true;
        }

        // ── SERVER → ALL CLIENTS: serialize cast origin + direction ────────────
        public override void WriteData(
            DataWriter     writer,
            PageController page,
            PlayerMovement caster,
            Vector3        spawnPos,
            Vector3        viewDirectionVector,
            int            level)
        {
            writer.Write(spawnPos.x);
            writer.Write(spawnPos.y);
            writer.Write(spawnPos.z);
            writer.Write(viewDirectionVector.x);
            writer.Write(viewDirectionVector.y);
            writer.Write(viewDirectionVector.z);
        }

        // ── ALL CLIENTS: deserialize and start beam visual ─────────────────────
        public override void SyncData(object[] values)
        {
            if (IsPrefab) return;
            try
            {
                var origin = new Vector3(
                    Convert.ToSingle(values[0]),
                    Convert.ToSingle(values[1]),
                    Convert.ToSingle(values[2]));
                var direction = new Vector3(
                    Convert.ToSingle(values[3]),
                    Convert.ToSingle(values[4]),
                    Convert.ToSingle(values[5]));
                StartCoroutine(PlayBeamSequence(origin, direction));
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogError("[MikuBeam] SyncData failed: " + e.Message);
            }
        }

        // ── SERVER: wait for song intro, then pulse a fireball at beam endpoint ──
        // Each tick: real game fireball explosion at level=0 (smallest size) with
        // LocalVolumetricFog destroyed the next frame to eliminate smoke stacking.
        // Blue lingering fire pools still spawn for colour theme.
        // LightningStrike provides reliable per-tick damage (no cooldown).
        // Direction is re-read from the player's camera every tick (includes pitch).
        // Falls back to body forward for remote/non-local players.
        private IEnumerator FireLightningLoop(PlayerMovement caster, Vector3 dir)
        {
            yield return new WaitForSeconds(BEAM_DELAY);

            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            // LightningStrike — no per-player cooldown, damage = Clamp(62-dist*5, 5, 100).
            MethodInfo lightningStrike = typeof(PlayerMovement).GetMethod("LightningStrike", flags);

            // PlayerMovement.playerCamera [Private] — the actual first-person camera.
            // Its transform.forward includes the pitch (up/down aim), unlike body.forward.
            // For remote/non-local players the camera is disabled, so we fall back to body.
            Camera playerCam = typeof(PlayerMovement)
                .GetField("playerCamera", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(caster) as Camera;

            // Find the game's explosion prefab from any FireballController loaded in memory.
            // Resources.FindObjectsOfTypeAll returns prefab instances even when not active.
            if (s_explosionPrefab == null)
            {
                var fbcType  = typeof(PlayerMovement).Assembly.GetType("FireballController");
                var expField = fbcType?.GetField("explosion",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (fbcType != null && expField != null)
                    foreach (UnityEngine.Object obj in Resources.FindObjectsOfTypeAll(fbcType))
                    {
                        var exp = expField.GetValue(obj) as GameObject;
                        if (exp != null) { s_explosionPrefab = exp; break; }
                    }
            }

            // Steal a scene particle material for the fallback / blue fire pools.
            if (s_particleMat == null)
                foreach (var psr in FindObjectsOfType<ParticleSystemRenderer>())
                    if (psr.sharedMaterial != null) { s_particleMat = psr.sharedMaterial; break; }

            // ExplosionController reflection — foge is the LocalVolumetricFog component
            // baked into the prefab. We destroy it before calling Explode so the
            // ExplosionFogRoutine coroutine has nothing to animate → zero smoke.
            var expCtrlType   = typeof(PlayerMovement).Assembly.GetType("ExplosionController");
            var fogeField     = expCtrlType?.GetField("foge", flags);
            var levelField    = expCtrlType?.GetField("level", flags);
            var explodeMethod = expCtrlType?.GetMethod("Explode", flags);

            UnityEngine.Debug.Log("[MikuBeam] Fireball loop ready | strike=" +
                (lightningStrike != null ? "found" : "missing") +
                " | cam=" + (playerCam != null ? (playerCam.enabled ? "active" : "disabled") : "none") +
                " | explosionPrefab=" + (s_explosionPrefab != null ? s_explosionPrefab.name : "none"));

            const float DAMAGE_RADIUS = 8f;
            float elapsed = 0f;
            while (elapsed < BEAM_DURATION)
            {
                try
                {
                    // Camera.forward includes pitch; body.forward is horizontal only.
                    // Use the camera when it's active (host/local player); otherwise body.
                    Vector3 liveDir = (playerCam != null && playerCam.enabled)
                        ? playerCam.transform.forward
                        : caster.transform.forward;
                    Vector3 eyePos   = caster.transform.position + Vector3.up * EYE_HEIGHT;
                    float   range    = GetBeamRange(eyePos, liveDir);
                    Vector3 endpoint = eyePos + liveDir * range;

                    // ── Visual: game fireball explosion (level=0, fog component removed) ──
                    if (s_explosionPrefab != null && explodeMethod != null)
                    {
                        var expGO   = Instantiate(s_explosionPrefab, endpoint, Quaternion.identity);
                        var expCtrl = expGO.GetComponent(expCtrlType);
                        if (expCtrl != null)
                        {
                            // Destroy fog component BEFORE Explode — the coroutine
                            // ExplosionFogRoutine then has nothing to animate, so no smoke.
                            var fogComp = fogeField?.GetValue(expCtrl) as Component;
                            if (fogComp != null) Destroy(fogComp);
                            levelField?.SetValue(expCtrl, 0);   // smallest explosion
                            explodeMethod.Invoke(expCtrl, new object[] { caster.gameObject });
                        }
                    }
                    else
                    {
                        SpawnBlueImpact(endpoint);  // fallback if prefab not yet loaded
                    }

                    // ── Visual: lingering blue fire on the ground ─────────────────
                    StartCoroutine(SpawnBlueFire(endpoint));

                    // ── Damage: LightningStrike per nearby player, caster excluded ─
                    if (lightningStrike != null)
                        foreach (PlayerMovement pm in FindObjectsOfType<PlayerMovement>())
                        {
                            if (pm.gameObject == caster.gameObject) continue;
                            if (Vector3.Distance(pm.transform.position, endpoint) > DAMAGE_RADIUS) continue;
                            try { lightningStrike.Invoke(pm, new object[] { endpoint, caster.gameObject }); }
                            catch (Exception ex) { UnityEngine.Debug.LogWarning("[MikuBeam] LightningStrike: " + (ex.InnerException?.Message ?? ex.Message)); }
                        }
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogWarning("[MikuBeam] Tick error: " + ex.Message);
                }

                yield return new WaitForSeconds(LIGHTNING_INTERVAL);
                elapsed += LIGHTNING_INTERVAL;
            }
        }

        // Game explosion prefab grabbed from any FireballController in memory.
        private static GameObject s_explosionPrefab = null;

        // Shared particle material sourced from an existing scene renderer — avoids
        // the invisible-default-material problem in HDRP.
        private static Material s_particleMat = null;

        // Spawns an outward burst of blue particles + a brief flash light.
        private static void SpawnBlueImpact(Vector3 pos)
        {
            var go = new GameObject("MikuBlueImpact");
            go.transform.position = pos;

            var ps   = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.duration        = 0.2f;
            main.loop            = false;
            main.startLifetime   = new ParticleSystem.MinMaxCurve(0.25f, 0.65f);
            main.startSpeed      = new ParticleSystem.MinMaxCurve(4f, 10f);
            main.startSize       = new ParticleSystem.MinMaxCurve(0.15f, 0.55f);
            main.startColor      = new ParticleSystem.MinMaxGradient(
                new Color(0.00f, 0.55f, 1.00f, 1.0f),
                new Color(0.60f, 0.92f, 1.00f, 0.8f));
            main.gravityModifier = new ParticleSystem.MinMaxCurve(0.25f);
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles    = 40;

            var emission = ps.emission;
            emission.rateOverTime = 0f;
            emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 25, 35, 1, 0.01f) });

            var shape = ps.shape;
            shape.enabled   = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius    = 0.3f;

            if (s_particleMat != null)
                ps.GetComponent<ParticleSystemRenderer>().sharedMaterial = s_particleMat;

            // Brief bright-blue flash light
            var lightGO = new GameObject("ImpactLight");
            lightGO.transform.SetParent(go.transform, false);
            var light       = lightGO.AddComponent<Light>();
            light.type      = LightType.Point;
            light.color     = new Color(0.30f, 0.70f, 1.00f);
            light.intensity = 18f;
            light.range     = 14f;

            UnityEngine.Object.Destroy(go, 2f);
        }

        // Waits one frame then drops 2 blue fire pools on the ground near endpoint.
        private IEnumerator SpawnBlueFire(Vector3 endpoint)
        {
            yield return null;

            for (int i = 0; i < 2; i++)
            {
                Vector3 offset = new Vector3(
                    UnityEngine.Random.Range(-1.5f, 1.5f),
                    0f,
                    UnityEngine.Random.Range(-1.5f, 1.5f));

                Vector3 origin    = endpoint + offset + Vector3.up * 2f;
                Vector3 groundPos = endpoint + offset;

                if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, 30f))
                    groundPos = hit.point;

                CreateBlueFirePool(groundPos);
            }
        }

        // Lingering upward blue flame at a ground position.
        private static void CreateBlueFirePool(Vector3 pos)
        {
            var go = new GameObject("MikuBlueFire");
            go.transform.position = pos;

            var ps   = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.duration        = 5f;
            main.loop            = false;
            main.startLifetime   = new ParticleSystem.MinMaxCurve(1.2f, 2.5f);
            main.startSpeed      = new ParticleSystem.MinMaxCurve(0.4f, 2.0f);
            main.startSize       = new ParticleSystem.MinMaxCurve(0.25f, 0.75f);
            main.startColor      = new ParticleSystem.MinMaxGradient(
                new Color(0.00f, 0.55f, 1.00f, 1.0f),
                new Color(0.30f, 0.90f, 1.00f, 0.6f));
            main.gravityModifier = new ParticleSystem.MinMaxCurve(-0.10f);
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles    = 60;

            var emission = ps.emission;
            emission.rateOverTime = new ParticleSystem.MinMaxCurve(15f);

            var shape = ps.shape;
            shape.enabled   = true;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle     = 15f;
            shape.radius    = 0.2f;

            if (s_particleMat != null)
                ps.GetComponent<ParticleSystemRenderer>().sharedMaterial = s_particleMat;

            // Soft cyan ambient light
            var lightGO = new GameObject("FlameLight");
            lightGO.transform.SetParent(go.transform, false);
            var light       = lightGO.AddComponent<Light>();
            light.type      = LightType.Point;
            light.color     = new Color(0.20f, 0.65f, 1.00f);
            light.intensity = 5f;
            light.range     = 8f;

            UnityEngine.Object.Destroy(go, 7f);
        }

        // ── ALL CLIENTS: audio + sustained 3-layer beam visual ─────────────────
        // FIX: local caster uses Camera.main.forward (live aim, same as before).
        // Observers use castDir (the direction at cast time), NOT their own camera.
        // The old bug was returning Camera.main.forward for ANY nearby observer.
        private IEnumerator PlayBeamSequence(Vector3 castOrigin, Vector3 castDir)
        {
            // Safety: if viewDirectionVector was zero, fall back to forward
            if (castDir.sqrMagnitude < 0.001f) castDir = Vector3.forward;
            castDir = castDir.normalized;

            Transform casterTf = FindNearestPlayer(castOrigin);
            bool      isCaster = IsLocalCaster(casterTf);

            StartCoroutine(ShowCountdown(casterTf, castOrigin));

            // ── Load audio ──────────────────────────────────────────────────────
            string dllDir  = Path.GetDirectoryName(typeof(MikuBeamLogic).Assembly.Location);
            string wavPath = Path.Combine(dllDir, "Sounds", "MikuBeam.wav");
            string fileUrl = "file:///" + wavPath.Replace('\\', '/');

            AudioClip clip = null;
            var req = UnityWebRequestMultimedia.GetAudioClip(fileUrl, AudioType.WAV);
            yield return req.SendWebRequest();
            if (req.result == UnityWebRequest.Result.Success)
                clip = DownloadHandlerAudioClip.GetContent(req);
            else
                UnityEngine.Debug.LogError("[MikuBeam] Audio load failed: " + req.error);
            req.Dispose();

            var audioObj = new GameObject("MikuBeamAudio");
            var src      = audioObj.AddComponent<AudioSource>();
            src.spatialBlend = 0f;
            src.volume       = 1f;
            src.priority     = 0;
            if (clip != null) { src.clip = clip; src.Play(); }

            yield return new WaitForSeconds(BEAM_DELAY);

            // ── Build three-layer glowing beam ──────────────────────────────────
            GameObject outerObj; LineRenderer outerLR;
            MakeBeamLayer("MikuBeamOuter", 5.0f,  new Color(0.2f, 0.8f, 1f, 0.22f), out outerObj, out outerLR);
            GameObject midObj;   LineRenderer midLR;
            MakeBeamLayer("MikuBeamMid",   1.8f,  new Color(0.3f, 0.9f, 1f, 0.9f),  out midObj,   out midLR);
            GameObject coreObj;  LineRenderer coreLR;
            MakeBeamLayer("MikuBeamCore",  0.25f, new Color(0.9f, 1f,  1f, 1f),     out coreObj,  out coreLR);

            var lightObj  = new GameObject("MikuBeamLight");
            var beamLight = lightObj.AddComponent<Light>();
            beamLight.type      = LightType.Point;
            beamLight.color     = new Color(0.3f, 0.85f, 1f);
            beamLight.intensity = 15f;
            beamLight.range     = 40f;

            // ── Lightning tip: jagged bolts at beam endpoint aligned to beam axis ──────
            // Bolts radiate along+around the beam direction so the tip looks like it's
            // crackling with electricity. The outer glow covers their base, making them
            // appear to emerge from the beam itself.
            const int BOLT_COUNT = 6;
            Shader tipShader = Shader.Find("Particles/Additive")
                            ?? Shader.Find("Particles/Standard Unlit")
                            ?? Shader.Find("Sprites/Default");
            var tipObj   = new GameObject("MikuBeamTip");
            var tipLight = tipObj.AddComponent<Light>();
            tipLight.type      = LightType.Point;
            tipLight.color     = new Color(0.7f, 0.95f, 1f);
            tipLight.intensity = 25f;
            tipLight.range     = 14f;

            var tipBolts = new LineRenderer[BOLT_COUNT];
            for (int bi = 0; bi < BOLT_COUNT; bi++)
            {
                var bgo = new GameObject("TipBolt" + bi);
                bgo.transform.SetParent(tipObj.transform);
                tipBolts[bi] = bgo.AddComponent<LineRenderer>();
                tipBolts[bi].useWorldSpace = true;
                tipBolts[bi].positionCount = 6;
                // Alternate thicker/thinner bolts for variety
                tipBolts[bi].startWidth = bi % 2 == 0 ? 0.07f : 0.04f;
                tipBolts[bi].endWidth   = 0f;
                if (tipShader != null) tipBolts[bi].material = new Material(tipShader);
                tipBolts[bi].startColor = new Color(0.85f, 0.97f, 1f, 1f);
                tipBolts[bi].endColor   = new Color(0.4f,  0.8f,  1f, 0f);
            }

            // ── Sustained beam loop ─────────────────────────────────────────────
            // Local caster gets live camera aim; observers see the fixed cast direction.
            float elapsed = 0f;
            while (elapsed < BEAM_DURATION)
            {
                Vector3 origin  = (casterTf != null ? casterTf.position : castOrigin) + Vector3.up * EYE_HEIGHT;
                Vector3 dir     = (isCaster && Camera.main != null) ? Camera.main.transform.forward : castDir;
                float   range   = GetBeamRange(origin, dir);
                Vector3 end     = origin + dir * range;
                float   flicker = 1f + UnityEngine.Random.Range(-0.04f, 0.04f);

                ApplyBeam(outerLR, origin, end, 5.0f  * flicker, new Color(0.2f, 0.8f, 1f, 0.22f),  new Color(0.3f, 0.9f, 1f, 0.04f));
                ApplyBeam(midLR,   origin, end, 1.8f  * flicker, new Color(0.3f, 0.9f, 1f, 0.9f),   new Color(0.4f, 0.95f, 1f, 0.35f));
                ApplyBeam(coreLR,  origin, end, 0.25f,           new Color(0.9f, 1f,  1f, 1f),       new Color(0.9f, 1f, 1f, 0.8f));

                // Update crackling lightning tip
                tipObj.transform.position = end;
                tipLight.intensity = 20f + UnityEngine.Random.Range(-8f, 8f);
                for (int bi = 0; bi < tipBolts.Length; bi++)
                {
                    // Each bolt shoots along the beam direction with random scatter
                    Vector3 boltDir = (dir + UnityEngine.Random.insideUnitSphere * 0.7f).normalized;
                    float   boltLen = UnityEngine.Random.Range(1.0f, 4.0f);
                    SetJaggedBolt(tipBolts[bi], end, boltDir, boltLen);
                    // Random flicker: ~75% chance visible each frame
                    tipBolts[bi].enabled = UnityEngine.Random.value > 0.25f;
                }

                lightObj.transform.position = origin;
                beamLight.intensity = (15f + UnityEngine.Random.Range(-1.5f, 1.5f)) * flicker;

                elapsed += Time.deltaTime;
                yield return null;
            }

            // ── Fade out over 0.5 s ─────────────────────────────────────────────
            float fade = 0f;
            while (fade < 0.5f)
            {
                fade += Time.deltaTime;
                float   t      = 1f - (fade / 0.5f);
                Vector3 origin = (casterTf != null ? casterTf.position : castOrigin) + Vector3.up * EYE_HEIGHT;
                Vector3 fadeDir = (isCaster && Camera.main != null) ? Camera.main.transform.forward : castDir;
                float   range  = GetBeamRange(origin, fadeDir);
                Vector3 end    = origin + fadeDir * range;

                ApplyBeam(outerLR, origin, end, 5.0f  * t, new Color(0.2f, 0.8f, 1f, 0.22f * t), new Color(0.3f, 0.9f, 1f, 0.04f * t));
                ApplyBeam(midLR,   origin, end, 1.8f  * t, new Color(0.3f, 0.9f, 1f, 0.9f  * t), new Color(0.4f, 0.95f, 1f, 0.35f * t));
                ApplyBeam(coreLR,  origin, end, 0.25f * t, new Color(0.9f, 1f,  1f, t),           new Color(0.9f, 1f, 1f, 0.8f * t));

                // Fade lightning tip
                tipObj.transform.position = end;
                tipLight.intensity = 20f * t;
                for (int bi = 0; bi < tipBolts.Length; bi++)
                    tipBolts[bi].enabled = t > 0.3f && UnityEngine.Random.value > 0.25f;

                beamLight.intensity = 15f * t;

                yield return null;
            }

            Destroy(outerObj);
            Destroy(midObj);
            Destroy(coreObj);
            Destroy(lightObj);
            Destroy(tipObj);

            if (src != null && src.clip != null)
            {
                float rem = src.clip.length - BEAM_DELAY - BEAM_DURATION - 0.5f;
                if (rem > 0f) yield return new WaitForSeconds(rem);
            }
            Destroy(audioObj);
        }

        // ── Countdown numbers (1 → 2 → 3) above caster's head during wind-up ──
        private IEnumerator ShowCountdown(Transform casterTf, Vector3 fallbackPos)
        {
            const float ABOVE_HEAD = 2.8f;

            yield return new WaitForSeconds(5f);

            var go = new GameObject("MikuCountdown");
            var tm = go.AddComponent<TextMesh>();
            tm.fontSize      = 200;
            tm.characterSize = 0.035f;
            tm.color         = new Color(0.25f, 0.75f, 1f);
            tm.anchor        = TextAnchor.MiddleCenter;
            tm.alignment     = TextAlignment.Center;

            var countdownLight = go.AddComponent<Light>();
            countdownLight.type      = LightType.Point;
            countdownLight.color     = new Color(0.25f, 0.75f, 1f);
            countdownLight.intensity = 80f;
            countdownLight.range     = 60f;

            float t = 0f;
            while (t < 5f)
            {
                tm.text = t < 1f ? "1" : t < 2.5f ? "2" : "3";
                Vector3 pos = (casterTf != null ? casterTf.position : fallbackPos) + Vector3.up * ABOVE_HEAD;
                go.transform.position = pos;
                if (Camera.main != null)
                    go.transform.rotation = Camera.main.transform.rotation;
                t += Time.deltaTime;
                yield return null;
            }

            Destroy(go);
        }

        // ── Static helpers ──────────────────────────────────────────────────────

        private static void MakeBeamLayer(string name, float width, Color color,
            out GameObject go, out LineRenderer lr)
        {
            go = new GameObject(name);
            lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.positionCount = 2;
            lr.startWidth    = width;
            lr.endWidth      = width;
            lr.startColor    = color;
            lr.endColor      = new Color(color.r, color.g, color.b, color.a * 0.1f);

            Shader sh = Shader.Find("Particles/Additive")
                     ?? Shader.Find("Particles/Standard Unlit")
                     ?? Shader.Find("Sprites/Default");
            if (sh != null) lr.material = new Material(sh) { color = color };
        }

        private static void ApplyBeam(LineRenderer lr, Vector3 from, Vector3 to,
            float width, Color startColor, Color endColor)
        {
            lr.SetPosition(0, from);
            lr.SetPosition(1, to);
            lr.startWidth = width;
            lr.endWidth   = Mathf.Max(width * 0.15f, 0.05f);
            lr.startColor = startColor;
            lr.endColor   = endColor;
        }

        private static float GetBeamRange(Vector3 origin, Vector3 dir)
        {
            Vector3    rayOrigin = origin + dir * 0.5f;
            RaycastHit hit;
            if (Physics.Raycast(rayOrigin, dir, out hit, BEAM_RANGE,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                return Mathf.Min(hit.distance + 0.5f, BEAM_RANGE);
            return BEAM_RANGE;
        }

        private static Transform FindNearestPlayer(Vector3 pos)
        {
            Transform best  = null;
            float     bestD = float.MaxValue;
            foreach (PlayerMovement pm in FindObjectsOfType<PlayerMovement>())
            {
                float d = Vector3.Distance(pm.transform.position, pos);
                if (d < bestD) { bestD = d; best = pm.transform; }
            }
            return best;
        }

        // Builds a jagged lightning bolt LineRenderer from 'start' in 'dir' for 'length' metres.
        // Intermediate points are randomly displaced perpendicular to the direction so it looks
        // like electricity arcing; start and end points stay on-axis.
        private static void SetJaggedBolt(LineRenderer lr, Vector3 start, Vector3 dir, float length)
        {
            int n = lr.positionCount;
            // Build two stable perpendicular axes
            Vector3 perp1 = Vector3.Cross(dir, Vector3.up);
            if (perp1.sqrMagnitude < 0.001f) perp1 = Vector3.Cross(dir, Vector3.right);
            perp1 = perp1.normalized;
            Vector3 perp2 = Vector3.Cross(dir, perp1).normalized;

            for (int i = 0; i < n; i++)
            {
                float t    = i / (float)(n - 1);
                // Max displacement peaks in the middle; start/end stay on-axis
                float disp = (i == 0 || i == n - 1) ? 0f : 0.35f * Mathf.Sin(t * Mathf.PI);
                Vector3 pos = start + dir * (length * t)
                    + perp1 * UnityEngine.Random.Range(-disp, disp)
                    + perp2 * UnityEngine.Random.Range(-disp, disp);
                lr.SetPosition(i, pos);
            }
        }

        // Returns true only if the given transform belongs to the local player.
        // Uses FishNet to find the locally-owned PlayerMovement and compares it.
        private static bool IsLocalCaster(Transform casterTf)
        {
            if (casterTf == null) return false;
            try
            {
                var conn = InstanceFinder.ClientManager?.Connection;
                if (conn == null) return false;
                foreach (var nob in conn.Objects)
                {
                    var pm = nob.GetComponent<PlayerMovement>();
                    if (pm != null && pm.transform == casterTf) return true;
                }
            }
            catch { }
            return false;
        }
    }
}