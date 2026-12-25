// ResQ Viz - Post-processing effects pipeline (selective bloom)
// SPDX-License-Identifier: Apache-2.0

import * as THREE from 'three';
import { EffectComposer }  from 'three/addons/postprocessing/EffectComposer.js';
import { RenderPass }      from 'three/addons/postprocessing/RenderPass.js';
import { UnrealBloomPass } from 'three/addons/postprocessing/UnrealBloomPass.js';
import { ShaderPass }      from 'three/addons/postprocessing/ShaderPass.js';
import { OutputPass }      from 'three/addons/postprocessing/OutputPass.js';
import { GTAOPass }        from 'three/addons/postprocessing/GTAOPass.js';
import { hideForAo, maskForBloom } from './passVisibility';
import { qualityTier, type QualityTier } from './qualityTier';
import { applyCutoutMsaa, msaaSamplesFor } from './renderPolicy';

/**
 * Resolution the bloom chain renders at, as a fraction of the viewport.
 *
 * Bloom is a blur; sampling it at full resolution pays for detail the blur then
 * discards. Half means a quarter of the pixels through a second full-scene
 * render and the whole blur chain.
 */
const BLOOM_SCALE = 0.5;

/**
 * GTAO whose G-buffer holds only solid geometry. `GTAOPass` renders the scene
 * once, with an override material that ignores sprite shapes, alpha cut-outs
 * and transparency, so those are hidden around it (see `passVisibility`).
 */
class SolidGtaoPass extends GTAOPass {
    override render(...args: Parameters<GTAOPass['render']>): void {
        const restore = hideForAo(this.scene);
        try {
            super.render(...args);
        } finally {
            restore();
        }
    }
}

/**
 * Cinematic color grade — the final display-space pass (runs AFTER OutputPass,
 * so it operates on tone-mapped, sRGB-encoded colour, which is the correct space
 * for a filmic grade). Gives the whole scene a somber, weighty, "real place"
 * feel instead of flat game render: gentle contrast, a
 * cool-shadow / warm-highlight split tone, a soft vignette, and fine animated
 * film grain. All tunable; keep it subtle so it enhances rather than distorts.
 */
const _GradeShader = {
    uniforms: {
        tDiffuse:      { value: null as THREE.Texture | null },
        uTime:         { value: 0 },
        uEnabled:      { value: 1 },
        uContrast:     { value: 1.1 },
        uSaturation:   { value: 1.0 },
        uShadowTint:   { value: new THREE.Color(0.008, 0.012, 0.022) }, // cool haze in shadows
        uHighlightTint:{ value: new THREE.Color(0.045, 0.028, 0.010) }, // warm sun in highlights
        uLift:         { value: 0.012 },   // atmospheric shadow lift
        uVignette:     { value: 0.34 },
        uGrain:        { value: 0.032 },
    },
    vertexShader: /* glsl */`
        varying vec2 vUv;
        void main() {
            vUv = uv;
            gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0);
        }
    `,
    fragmentShader: /* glsl */`
        uniform sampler2D tDiffuse;
        uniform float uTime, uEnabled, uContrast, uSaturation, uLift, uVignette, uGrain;
        uniform vec3  uShadowTint, uHighlightTint;
        varying vec2 vUv;

        float _hash(vec2 p) {
            p = fract(p * vec2(123.34, 345.45));
            p += dot(p, p + 34.345);
            return fract(p.x * p.y);
        }

        void main() {
            vec3 c = texture2D(tDiffuse, vUv).rgb;
            if (uEnabled < 0.5) { gl_FragColor = vec4(c, 1.0); return; }

            // Contrast S-curve around mid grey.
            c = (c - 0.5) * uContrast + 0.5;

            // Luma-based saturation pull-down.
            float l = dot(c, vec3(0.2126, 0.7152, 0.0722));
            c = mix(vec3(l), c, uSaturation);

            // Split tone: cool into shadows, warm into highlights.
            c += uShadowTint    * (1.0 - smoothstep(0.0, 0.55, l));
            c += uHighlightTint * smoothstep(0.45, 1.0, l);

            // Gentle shadow lift — reads as atmospheric haze filling the darks.
            c += uLift * (1.0 - l);

            // Soft vignette (1.0 at centre, dimming toward the corners).
            float vig = smoothstep(0.9, 0.25, length(vUv - 0.5));
            c *= mix(1.0, vig, uVignette);

            // Fine animated film grain — kills the sterile digital-flat look.
            // uTime is a per-frame integer counter, so the hash input shifts
            // each frame and the grain re-randomises.
            float g = _hash(vUv * vec2(1927.0, 1081.0) + uTime) - 0.5;
            c += g * uGrain;

            gl_FragColor = vec4(clamp(c, 0.0, 1.0), 1.0);
        }
    `,
};

/** Additively blends the bloom render target onto the main scene render. */
const _BlendShader = {
    uniforms: {
        baseTexture:  { value: null as THREE.Texture | null },
        bloomTexture: { value: null as THREE.Texture | null },
    },
    vertexShader: /* glsl */`
        varying vec2 vUv;
        void main() {
            vUv = uv;
            gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0);
        }
    `,
    fragmentShader: /* glsl */`
        uniform sampler2D baseTexture;
        uniform sampler2D bloomTexture;
        varying vec2 vUv;
        void main() {
            gl_FragColor = texture2D(baseTexture, vUv) + vec4(texture2D(bloomTexture, vUv).rgb, 0.0);
        }
    `,
};

export class PostFx {
    private readonly _bloomComposer: EffectComposer;
    private readonly _finalComposer: EffectComposer;
    private readonly _renderer: THREE.WebGLRenderer;
    private readonly _scene: THREE.Scene;
    private _bloomPass: UnrealBloomPass;
    private _blendPass: ShaderPass;
    private _gtaoPass: GTAOPass;
    private _gradePass: ShaderPass;
    private _bloomEnabled = false;
    private _pixelRatio: number;
    private readonly _tier: QualityTier;
    private _time = 0;

    constructor(
        renderer: THREE.WebGLRenderer,
        scene:    THREE.Scene,
        camera:   THREE.Camera,
        width:    number,
        height:   number,
        tier:     QualityTier = qualityTier(),
    ) {
        this._renderer = renderer;
        this._scene = scene;
        this._pixelRatio = renderer.getPixelRatio();
        this._tier = tier;

        // ── Bloom composer ─────────────────────────────────────────────────
        // Renders only emissive objects (everything else is black).
        // Bloom renders at half resolution.
        //
        // It is a blur, so the extra samples are thrown away by the blur itself;
        // the additive blend upsamples it back and the difference is not
        // visible. Measured under a software rasteriser, where render cost
        // dominates, the bloom pass was 42% of the whole frame — 1970 ms
        // against 1128 ms with it off entirely — because it costs a SECOND
        // full-scene render plus the blur chain. Quartering its pixels is the
        // standard way to buy most of that back without losing the effect.
        //
        // Bloom is off by default, and then neither this composer nor the
        // blend pass runs at all.
        this._bloomComposer = new EffectComposer(renderer);
        // Applied at construction as well as on resize: EffectComposer sizes its
        // render targets from the renderer's drawing buffer, so setting only the
        // pass resolution and the resize path left it full-size until the first
        // resize — measured as no change at all, which is how this was caught.
        this._bloomComposer.setSize(width * BLOOM_SCALE, height * BLOOM_SCALE);
        this._bloomComposer.renderToScreen = false;
        // Cleared to black, not the sky/fog clear colour, which the blend
        // would otherwise add to the whole frame.
        this._bloomComposer.addPass(new RenderPass(scene, camera, null, new THREE.Color(0x000000), 1));
        const bloom = new UnrealBloomPass(
            new THREE.Vector2(width * BLOOM_SCALE, height * BLOOM_SCALE),
            0.55,   // strength — can afford higher since only emissives trigger it
            0.6,    // radius   — glow spread
            0.0,    // threshold — 0 catches everything non-black (i.e. emissives after darken)
        );
        this._bloomPass = bloom;
        this._bloomComposer.addPass(bloom);

        // ── Final composer ─────────────────────────────────────────────────
        // Full scene + blend bloom + ACES output (SAOPass removed — halos on terrain)
        // ShaderPass: 'baseTexture' is auto-set to the previous pass's output
        const blendPass = new ShaderPass(_BlendShader, 'baseTexture');
        blendPass.uniforms['bloomTexture']!.value = this._bloomComposer.renderTarget2!.texture;
        blendPass.enabled = false;
        this._blendPass = blendPass;

        // OutputPass tone-maps (ACES) + encodes to sRGB. The color grade runs
        // LAST, on that display-referred output — the correct space for a
        // filmic grade + vignette + grain. Being last, it renders to screen.
        const gradePass = new ShaderPass(_GradeShader);
        this._gradePass = gradePass;

        this._finalComposer = new EffectComposer(renderer);
        // MSAA. Rendering through a composer loses the canvas's own, so the
        // colour buffers carry it.
        const samples = msaaSamplesFor(tier, this._pixelRatio);
        this._applyMsaa(samples);
        // The ratio may have changed while this chunk loaded, after materials
        // were already built for the old one.
        applyCutoutMsaa(scene, samples > 0);
        this._finalComposer.addPass(new RenderPass(scene, camera));
        // Ground-truth ambient occlusion on the full lit scene, inserted BEFORE
        // the additive bloom blend so AO deepens crevices without dimming the
        // emissive nav-lights. GTAO (horizon-based) replaces the old SAOPass,
        // whose screen-space radius haloed terrain silhouettes. screenSpaceRadius
        // keeps the AO kernel stable across this scene's 0.5–40000 m depth range.
        const gtao = new SolidGtaoPass(scene, camera, width, height);
        gtao.enabled = tier.ssaoDefault;
        gtao.output = GTAOPass.OUTPUT.Default;
        gtao.updateGtaoMaterial({
            radius:            0.5,
            distanceExponent:  1.0,
            thickness:         1.0,
            scale:             1.0,
            samples:           16,
            distanceFallOff:   1.0,
            screenSpaceRadius: true,
        });
        this._gtaoPass = gtao;
        this._finalComposer.addPass(gtao);
        this._finalComposer.addPass(blendPass);
        this._finalComposer.addPass(new OutputPass());
        this._finalComposer.addPass(gradePass);
    }

    /**
     * Give the colour buffers this many MSAA samples. Both of them: the passes
     * swap buffers, and which one the RenderPass draws into depends on which are
     * enabled. Set on the composer's own targets rather than by handing it one,
     * which would make it read device pixels as CSS pixels.
     */
    private _applyMsaa(samples: number): void {
        for (const target of [this._finalComposer.renderTarget1, this._finalComposer.renderTarget2]) {
            if (target.samples === samples) continue;
            target.samples = samples;
            // A target already on the GPU keeps its old storage until disposed.
            target.dispose();
        }
    }

    render(): void {
        // Advance grain animation. A frame-tick counter is enough — the grain
        // only needs to change frame-to-frame, not track wall-clock time.
        this._time = (this._time + 1) % 1000;
        this._gradePass.uniforms['uTime']!.value = this._time;

        if (this._bloomEnabled) this._renderBloom();

        // The renderer's shadow map is manual (see Scene). Asked for here, after
        // the bloom mask is gone: built during it, the black stand-ins would be
        // what casts. Later renders this frame reuse the map.
        this._renderer.shadowMap.needsUpdate = true;
        this._finalComposer.render();
    }

    private _renderBloom(): void {
        const restore = maskForBloom(this._scene);
        try {
            this._bloomComposer.render();
        } finally {
            restore();
        }
    }

    setSize(width: number, height: number): void {
        // EffectComposer keeps the ratio it was built with until told.
        const ratio = this._renderer.getPixelRatio();
        if (ratio !== this._pixelRatio) {
            this._pixelRatio = ratio;
            // Sample count follows density; see ./renderPolicy.
            const msaaSamples = msaaSamplesFor(this._tier, ratio);
            this._applyMsaa(msaaSamples);
            applyCutoutMsaa(this._scene, msaaSamples > 0);
            this._bloomComposer.setPixelRatio(ratio);
            this._finalComposer.setPixelRatio(ratio);
        }
        // The composers size every pass, GTAO included, in device pixels.
        this._bloomComposer.setSize(width * BLOOM_SCALE, height * BLOOM_SCALE);
        this._finalComposer.setSize(width, height);
    }

    setBloomStrength(v: number): void { this._bloomPass.strength = v; }
    setBloomEnabled(v: boolean): void {
        this._bloomEnabled = v;
        this._blendPass.enabled = v;
    }
    setSsaoEnabled(v: boolean): void  { this._gtaoPass.enabled = v; }
    /** Blend strength of the AO term (0 = none, 1 = full). */
    setSsaoIntensity(v: number): void { this._gtaoPass.blendIntensity = v; }

    /** Toggle the cinematic color-grade pass (grade + vignette + grain). */
    setColorGradeEnabled(v: boolean): void {
        this._gradePass.uniforms['uEnabled']!.value = v ? 1 : 0;
    }
}
