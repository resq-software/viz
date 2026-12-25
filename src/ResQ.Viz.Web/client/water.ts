// Copyright 2026 ResQ Systems, Inc.
// SPDX-License-Identifier: Apache-2.0
// Licensed under the Apache License, Version 2.0
// (see https://www.apache.org/licenses/LICENSE-2.0)

import * as THREE from 'three';
import { Water } from 'three/addons/objects/Water.js';
import { loadTexture } from './assetLoader';
import { sunDirection, SUN_COLOR, DEFAULT_SUN_ELEVATION_DEG, DEFAULT_SUN_AZIMUTH_DEG } from './lighting';
import { getLogger } from './log';
import { prefersReducedMotion } from './reducedMotion';
import { DEFAULT_WIND_MPS, seaStateForWind, type SeaState } from './seaState';
import { gateMirrorRender } from './waterMirror';
import { qualityTier } from './qualityTier';
import { waterLook } from './floodLook';

const log = getLogger('water');

// Reflective Water surface lifecycle — owns the Water instance, normal-map
// hot-swap, and per-frame uniform tick. Extracted from terrain.ts so the
// Three.js water addon and texture-loading state stay separate from terrain
// mesh generation.

const _normalsPlaceholder: THREE.Texture = (() => {
    // 1×1 white seed so the Water uniform slot is non-null until the real
    // normals texture finishes loading. The Water addon takes its normal map
    // at construction time; the swap below avoids a material recompile.
    const data = new Uint8Array([255, 255, 255, 255]);
    const tex = new THREE.DataTexture(data, 1, 1, THREE.RGBAFormat);
    tex.needsUpdate = true;
    return tex;
})();

let _instance: Water | null = null;
let _cachedNormals: THREE.Texture | null = null;
let _normalsLoadStarted = false;

// ── Shader compile-failure fallback ─────────────────────────────────────────
//
// The Water addon compiles a bespoke reflection program ("MirrorShader") lazily
// on first render, and this module rewrites its GLSL further (_patchShoreShading).
// A third-party shader we mutate can fail to compile on a driver we never tested
// — WebGL shader support is not uniform across GPUs — and when a material's
// program fails, three renders that object as nothing. The lake would then
// vanish on that GPU while every other surface is fine, with only a console
// error to show for it.
//
// The guard below turns that silent disappearance into a visible, degraded
// surface: a renderer error hook detects a Water-program failure and flips
// `_shaderFailed`; the next tickWater swaps the reflective material for a plain,
// always-compilable one. `_shaderFailed` is sticky so a preset rebuild goes
// straight to the fallback instead of re-failing on every switch.
let _shaderGuardInstalled = false;
let _shaderFailed = false;
let _fallbackApplied = false;
let _fallbackColor = 0x0e2a3d;

// Mirror target edge length, pixels. Null until someone overrides the tier's.
let _mirrorSize: number | null = null;

// Kept at module scope like the sun: a preset switch rebuilds the mesh, and the
// weather must survive it.
let _sea: SeaState = seaStateForWind(DEFAULT_WIND_MPS);
let _operatorWind = false;
let _flood = false;

/**
 * Grid resolution of the water plane when a depth sampler is supplied.
 *
 * 256 gives one vertex every ~15 m across the 4 km world — finer than the
 * shoreline needs, coarse enough that the whole surface is ~66 k vertices.
 */
const SHORE_SEGMENTS = 256;

/** Depth, metres, past which every part of the water surface is fully opaque. */
const SHORE_FADE_M = waterLook(false).shoreFadeM;

/** Metres of depth over which the shallow tint gives way to the deep colour. */
const SHALLOW_DEPTH_M = 22.0;

// The reflection constants are set for operator readability, not physics. The
// Preetham sky near the horizon is several times brighter than the lit land, so
// an honest grazing-angle mirror turns distant water the same near-white as the
// sky and the shoreline disappears.

/**
 * Ceiling on the luminance of what the mirror returns, linear scene radiance.
 * The sky near the horizon is brighter than this and everything else is not, so
 * only the sky is held down and the reflections of land and hulls are untouched.
 */
const REFLECT_CEILING = 1.0;

/** How far the reflection is pulled toward the hue of the water. */
const REFLECT_HUE = 0.4;

/** Sine of the depression angle under which a sight line starts to count as skimming. */
const GRAZE_SINE = 0.3;

/** Colour of a flood's waterline, linear scene radiance. */
const WATERLINE_COLOR = new THREE.Color().setRGB(0.45, 0.56, 0.68);

/** Metres inside the ground's edge at which the sea starts turning to haze. */
const RIM_HAZE_M = 500;

/** How much of the water's body colour is mixed into what it reflects. */
const REFLECT_TINT = 0.35;

/**
 * Scale on the addon's specular term, whose exponent and strength are baked into
 * its shader (`shiny 100, spec 2`) and are not configurable. At full strength the
 * sun's glint punches a hole through the surface at this scene's exposure.
 */
const SPECULAR_SCALE = 0.65;

/**
 * A lighter, slightly desaturated copy of the deep colour, so every preset's
 * water keeps its own identity in the shallows.
 */
function _shallowColor(deep: THREE.Color): THREE.Color {
    const hsl = deep.getHSL({ h: 0, s: 0, l: 0 }, THREE.SRGBColorSpace);
    return new THREE.Color().setHSL(
        hsl.h, hsl.s * 0.75, Math.min(hsl.l * 1.6 + 0.08, 0.5), THREE.SRGBColorSpace,
    );
}

/** Push the current sea state into a reflective material, if it has one. */
function _applySeaState(water: Water): void {
    // `?.`: the fallback surface is a MeshStandardMaterial with no uniforms.
    const u = water.material.uniforms;
    if (u?.['distortionScale']) u['distortionScale'].value = _sea.distortionScale;
    if (u?.['size']) u['size'].value = _sea.size;
    const look = waterLook(_flood);
    if (u?.['uChop']) u['uChop'].value = _sea.chop * look.chopScale;
    if (u?.['uSunBody']) u['uSunBody'].value = look.sunBody;
    if (u?.['uMaxReflect']) u['uMaxReflect'].value = look.maxReflect;
    if (u?.['uGrazeReflect']) u['uGrazeReflect'].value = look.grazeReflect;
    if (u?.['uShallowLift']) u['uShallowLift'].value = look.shallowLift;
    if (u?.['uShoreFade']) u['uShoreFade'].value = look.shoreFadeM;
    if (u?.['uWaterline']) u['uWaterline'].value = look.waterlinePx;
}

/**
 * Writes each vertex's water depth into an `aDepth` attribute.
 *
 * Depth, not height: the shader wants "how much water stands here", which is
 * zero on dry land and grows as the bed falls away. Clamped at zero so terrain
 * standing proud of the water level does not drive the fade negative.
 *
 * `aShore` is the same depth left signed, so that its zero crossing between two
 * vertices falls where the water meets the ground. The waterline is drawn there.
 */
function _attachDepth(
    geo: THREE.BufferGeometry,
    waterLevel: number,
    sampler?: (x: number, z: number) => number,
    bedHalf = Infinity,
): void {
    const pos = geo.getAttribute('position');
    const depth = new Float32Array(pos.count);
    const shore = new Float32Array(pos.count);
    if (sampler) {
        for (let i = 0; i < pos.count; i++) {
            // The plane is authored in XY and laid flat by the mesh, so local
            // +Y is world -Z.
            const x = pos.getX(i);
            const z = -pos.getY(i);
            let d = waterLevel - sampler(
                THREE.MathUtils.clamp(x, -bedHalf, bedHalf),
                THREE.MathUtils.clamp(z, -bedHalf, bedHalf),
            );
            // Past the ground there is only sky to fade out to, so the surface
            // stays opaque. It carries the edge's depth outward: a step to the
            // deep value there showed as a dashed line of sky along the horizon.
            if (Math.max(Math.abs(x), Math.abs(z)) > bedHalf) d = Math.max(d, SHORE_FADE_M);
            depth[i] = d > 0 ? d : 0;
            shore[i] = d;
        }
    } else {
        // No sampler: every vertex is "deep", so the fade is a no-op and the
        // surface renders exactly as it did before this existed.
        depth.fill(SHALLOW_DEPTH_M);
        shore.fill(SHALLOW_DEPTH_M);
    }
    geo.setAttribute('aDepth', new THREE.BufferAttribute(depth, 1));
    geo.setAttribute('aShore', new THREE.BufferAttribute(shore, 1));
}

/**
 * Patches the addon's shaders in place to fade the surface out at the shoreline
 * and at the world's edge, lift shallow water toward a shallower colour and
 * draw a flood's waterline.
 *
 * Why patch rather than configure: the addon mixes a Fresnel reflectance
 * between `waterColor` and the mirror sample, and that mix is the whole
 * appearance. At a grazing angle reflectance approaches 1 and the surface shows
 * the raw sky; looking down it approaches 0.02 and shows `waterColor`, which the
 * presets set very dark. The result was a lake rendered as two materials with a
 * hard diagonal terminator between them — a bright half and a near-black half —
 * plus an aliased edge wherever the plane cut the terrain. Nothing in the
 * addon's options reaches any of that.
 *
 * Called before the material has ever been compiled, so mutating the shader
 * strings is enough and no recompile has to be forced.
 */
function _patchShoreShading(water: Water, groundHalf: number, planeHalf: number): void {
    const mat = water.material as THREE.ShaderMaterial;

    // Values that differ for a flood are overwritten by _applySeaState.
    const open = waterLook(false);
    mat.uniforms['uShoreFade'] = { value: open.shoreFadeM };
    mat.uniforms['uShallowLift'] = { value: open.shallowLift };
    mat.uniforms['uSunBody'] = { value: open.sunBody };
    mat.uniforms['uWaterline'] = { value: open.waterlinePx };
    mat.uniforms['uLineColor'] = { value: WATERLINE_COLOR };
    // Haze start, ground edge and plane edge, as distances from the origin along
    // the longer axis. Out of reach when the ground has no stated edge.
    mat.uniforms['uRim'] = {
        value: Number.isFinite(groundHalf)
            ? new THREE.Vector3(groundHalf - RIM_HAZE_M, groundHalf, planeHalf)
            : new THREE.Vector3(1e8, 2e8, 3e8),
    };
    mat.uniforms['uShallowDepth'] = { value: SHALLOW_DEPTH_M };
    mat.uniforms['uShallowColor'] = {
        value: _shallowColor(mat.uniforms['waterColor']!.value as THREE.Color),
    };
    mat.uniforms['uChop'] = { value: _sea.chop };
    mat.uniforms['uMaxReflect'] = { value: open.maxReflect };
    mat.uniforms['uReflectTint'] = { value: REFLECT_TINT };
    mat.uniforms['uSpecular'] = { value: SPECULAR_SCALE };
    mat.uniforms['uReflectCeiling'] = { value: REFLECT_CEILING };
    mat.uniforms['uReflectHue'] = { value: REFLECT_HUE };
    mat.uniforms['uGrazeReflect'] = { value: open.grazeReflect };
    mat.uniforms['uGrazeSine'] = { value: GRAZE_SINE };

    mat.vertexShader = mat.vertexShader
        .replace(
            'uniform float time;',
            'uniform float time;\nattribute float aDepth;\nattribute float aShore;\nvarying float vDepth;\nvarying float vShore;',
        )
        .replace(
            'mirrorCoord = modelMatrix * vec4( position, 1.0 );',
            'vDepth = aDepth;\n\t\t\t\t\tvShore = aShore;\n\t\t\t\t\tmirrorCoord = modelMatrix * vec4( position, 1.0 );',
        );

    mat.fragmentShader = mat.fragmentShader
        .replace(
            'uniform vec3 waterColor;',
            'uniform vec3 waterColor;\nuniform float uShoreFade;\nuniform float uShallowDepth;\nuniform vec3 uShallowColor;\n'
            + 'uniform float uChop;\nuniform float uMaxReflect;\nuniform float uReflectTint;\n'
            + 'uniform float uSpecular;\nuniform float uReflectCeiling;\nuniform float uReflectHue;\n'
            + 'uniform float uGrazeReflect;\nuniform float uGrazeSine;\nuniform float uShallowLift;\n'
            + 'uniform float uSunBody;\nuniform float uWaterline;\nuniform vec3 uLineColor;\nuniform vec3 uRim;\n'
            + 'varying float vDepth;\nvarying float vShore;',
        )
        // Sea state: the addon bakes the normal's horizontal weight at 1.5, and
        // that, more than ripple size, is what separates a chop from a calm.
        .replace(
            'noise.xzy * vec3( 1.5, 1.0, 1.5 )',
            'noise.xzy * vec3( uChop, 1.0, uChop )',
        )
        // Shallow water is lighter, because less of the column absorbs the light
        // coming back out of it. Without this the shallows are the same near-black
        // as the deep, which is what made a lake read as one flat cut-out.
        //
        // (Every replacement below emits terse GLSL on purpose: shader source is a
        // string literal, so a comment written inside one is shipped to every
        // client in the entry bundle, where the budget is measured. The reasoning
        // lives out here, where the minifier strips it.)
        .replace(
            'vec3 scatter = max( 0.0, dot( surfaceNormal, eyeDirection ) ) * waterColor;',
            'float shoal = 1.0 - clamp( vDepth / uShallowDepth, 0.0, 1.0 );\n'
            + 'vec3 bodyColor = mix( waterColor, uShallowColor, shoal * shoal * uShallowLift );\n'
            + 'vec3 scatter = max( 0.0, dot( surfaceNormal, eyeDirection ) ) * bodyColor;',
        )
        // Corrections to the addon's mix, all about what the far half of a sea
        // looks like. Fresnel drives reflectance to 1 at a grazing angle, and the
        // sample there is the horizon sky, several times brighter than anything on
        // the ground; through ACES it came out near-white, so the sea merged with
        // the sky and the coast went with it. So: the sample's luminance is
        // capped, its hue is pulled toward the water's own (a pale sky reflects
        // blue-grey), and reflectance is capped lower still for sight lines that
        // skim the surface. The angle is taken against the flat plane, not the
        // ripple normal, so the hand-over is smooth.
        .replace(
            'vec3 albedo = mix( ( sunColor * diffuseLight * 0.3 + scatter ) * getShadowMask(), reflectionSample + specularLight, reflectance );',
            'float mirrorLum = dot( reflectionSample, vec3( 0.2126, 0.7152, 0.0722 ) );\n'
            + 'vec3 waterHue = waterColor / max( max( waterColor.r, waterColor.g ), max( waterColor.b, 0.001 ) );\n'
            + 'vec3 mirrored = reflectionSample * ( uReflectCeiling / max( mirrorLum, uReflectCeiling ) )'
            + ' * mix( vec3( 1.0 ), waterHue, uReflectHue );\n'
            + 'float graze = 1.0 - smoothstep( 0.0, uGrazeSine, eyeDirection.y );\n'
            + 'vec3 albedo = mix( ( sunColor * diffuseLight * 0.3 * uSunBody + scatter ) * getShadowMask(),'
            + ' mix( mirrored, bodyColor, uReflectTint ) + specularLight * uSpecular,'
            + ' min( reflectance, mix( uMaxReflect, uGrazeReflect, graze ) ) );',
        )
        // The edge of the surface, in four parts.
        // - The fade where the bed rises to meet it, so the plane does not end in
        //   a hard aliased line against the terrain it intersects.
        // - No fade at range: a skimming sight line through a faded texel can run
        //   past the end of the ground and show sky as a pale fleck.
        // - A flood's waterline, a set number of pixels wide whatever the slope.
        // - Past the ground, the sea turns to haze and then thins out, so the
        //   world does not end in a ruled edge against the sky.
        .replace(
            'gl_FragColor = vec4( outgoingLight, alpha );',
            'float edgePx = max( vShore, 0.0 ) / max( fwidth( vShore ), 0.0001 );\n'
            + 'float line = uWaterline > 0.0 ? 1.0 - smoothstep( uWaterline, uWaterline + 1.0, edgePx ) : 0.0;\n'
            + 'float farSolid = smoothstep( 600.0, 1500.0, distance ) * step( 0.001, vDepth );\n'
            + 'float rimDist = max( abs( worldPosition.x ), abs( worldPosition.z ) );\n'
            + 'vec3 shaded = mix( outgoingLight, uLineColor, line );\n'
            + '#ifdef USE_FOG\n'
            + 'shaded = mix( shaded, fogColor, smoothstep( uRim.x, uRim.z, rimDist ) );\n'
            + '#endif\n'
            + 'float cover = max( smoothstep( 0.0, uShoreFade, vDepth ), max( farSolid, line ) );\n'
            + 'gl_FragColor = vec4( shaded, alpha * cover * ( 1.0 - smoothstep( uRim.y, uRim.z, rimDist ) ) );',
        );
}

// Canonical sun direction, kept at module scope so the value scene.ts pushes
// during init (via updateWaterSunDirection, before any Water exists) survives
// until the terrain builds the Water instance — and persists across the
// preset-driven water rebuilds that would otherwise reset it to a default.
// Seeded from the same helper the scene uses, so the pre-init fallback matches
// the real default. The previous literal (0.45, 0.88, 0.25) normalised to
// ~(0.443, 0.867, 0.246), whose z is the opposite sign to
// sunDirection(40, 135) ~ (0.542, 0.643, -0.542) — the glint pointed across the
// scene from the Sky sun until the first updateWaterSunDirection call.
const _sunDir = sunDirection(DEFAULT_SUN_ELEVATION_DEG, DEFAULT_SUN_AZIMUTH_DEG);

async function _loadNormals(): Promise<void> {
    if (_normalsLoadStarted || _cachedNormals) return;
    _normalsLoadStarted = true;
    try {
        const tex = await loadTexture('/textures/waternormals.jpg');
        tex.wrapS = THREE.RepeatWrapping;
        tex.wrapT = THREE.RepeatWrapping;
        // Cache so subsequent buildWaterMesh calls reuse the loaded texture
        // instead of reverting to the placeholder during preset rebuilds.
        // Read _instance once after await so a swap mid-load can't leave a
        // dropped texture or hit a disposed instance.
        _cachedNormals = tex;
        const target = _instance;
        if (target) {
            // Same guard, and here it is the difference between a diagnosis and
            // a misdiagnosis rather than a crash: this deref sits inside the try
            // below, so a fallback applied while the texture was in flight was
            // caught and logged as "water normals load failed". The load had
            // succeeded — the swap is what made it inapplicable — and the
            // warning sent the next reader after the wrong subsystem.
            const u = target.material.uniforms?.['normalSampler'];
            if (u) u.value = tex;
        }
    } catch (err) {
        log.warn('water normals load failed, keeping flat water', { err });
    }
}

/**
 * Build the reflective water plane for the active terrain preset. Registers
 * the result as the active instance so {@link tickWater} can advance its
 * shader clock, and kicks off the lazy normals load.
 *
 * Caller is responsible for adding the returned mesh to the scene and for
 * invoking {@link disposeWaterMesh} when the terrain rebuilds.
 */
export function buildWaterMesh(opts: {
    size: number;
    waterLevel: number;
    fog: boolean;
    waterColor?: number;
    /**
     * Terrain height at a world point, used to give each vertex the depth of
     * water standing over it. Omit it and the surface renders at full opacity
     * everywhere, exactly as it did before depth existed.
     */
    depthSampler?: (x: number, z: number) => number;
    /**
     * Edge length of the ground under the water, centred on the origin. The
     * surface stays opaque from its last vertex inside that edge outward.
     * Omit it and the ground is taken to reach everywhere.
     */
    bedSize?: number;
}): Water {
    // Subdivided, where this used to be two triangles. The shore fade reads a
    // per-vertex depth, and a single quad can only interpolate between its four
    // corners — which puts the "shoreline" halfway across the map. The extra
    // vertices are a rounding error beside the terrain mesh and they buy a
    // shoreline that follows the actual coast.
    const segments = opts.depthSampler ? SHORE_SEGMENTS : 1;
    const geo = new THREE.PlaneGeometry(opts.size, opts.size, segments, segments);
    // One grid cell inside the edge, so that no triangle still fading reaches
    // past the ground.
    const bedHalf = opts.bedSize === undefined ? Infinity : opts.bedSize / 2 - opts.size / segments;
    _attachDepth(geo, opts.waterLevel, opts.depthSampler, bedHalf);

    const mirrorSize = _mirrorSize ?? qualityTier().mirrorSize;
    const water = new Water(geo, {
        textureWidth:    mirrorSize,
        textureHeight:   mirrorSize,
        waterNormals:    _cachedNormals ?? _normalsPlaceholder,
        // Shared canonical sun so the water's specular glint lands where the
        // visible Sky sun and terrain shadows say it should (see ./lighting).
        // Use the canonical direction, not a recomputed default: scene.ts may
        // already have applied a scenario sun via applyEnvironment, and a
        // preset switch rebuilds this mesh. Recomputing the default here made
        // the glint disagree with the Sky and the shadows until the next
        // applyEnvironment. Cloned so the addon cannot alias the module vector.
        sunDirection:    _sunDir.clone(),
        sunColor:        SUN_COLOR,
        // Caller override kept from main; default is the WIP's deep teal.
        waterColor:      opts.waterColor ?? 0x0e2a3d,
        fog:             opts.fog,
    });

    if (opts.depthSampler) {
        _patchShoreShading(
            water, opts.bedSize === undefined ? Infinity : opts.bedSize / 2, opts.size / 2,
        );
        // The shore fade writes a varying alpha, which does nothing at all
        // unless the material actually blends. The addon leaves `transparent`
        // false because its own alpha is a constant 1.
        const mat = water.material as THREE.ShaderMaterial;
        mat.transparent = true;
        // Keep writing depth: the surface is still an opaque body of water for
        // everything below it, and dropping depth writes let submerged terrain
        // sort through the middle of the lake.
        mat.depthWrite = true;
    }

    // `size` sets ripple frequency (the normal map tiles every ~103/size
    // world-m) and is not in the addon's options type, so it and the rest of
    // the sea state are written to the uniforms directly.
    _applySeaState(water);
    gateMirrorRender(water);
    // No `receiveShadow`: an aircraft's shadow on open water is a dark
    // airframe-shaped mark well away from it, and reads as a second contact.
    // Transparent only for the shore fade: still solid ground to the AO pass.
    water.userData['aoOccluder'] = true;
    // Drawn before every other transparent object. Hazard rings, ripples and
    // wakes do not write depth, so a surface sorted after one paints over it.
    if (water.material.transparent) water.renderOrder = -1;

    // The mesh is rotated, never the geometry: the addon takes its mirror plane
    // from the mesh's local +Z, so a flat geometry on an unrotated mesh reflects
    // about a vertical wall.
    water.rotation.x = -Math.PI / 2;
    water.position.y = opts.waterLevel;
    _instance = water;
    // Feed the compile-failure fallback: the colour that tints the plain
    // surface, and a per-instance reset so a rebuild re-attempts the reflective
    // shader — or, if it has already failed on this GPU, drops to the fallback
    // on this instance's first tick rather than re-rendering the broken program.
    _fallbackColor = opts.waterColor ?? 0x0e2a3d;
    _fallbackApplied = false;
    if (!_cachedNormals) void _loadNormals();
    return water;
}

/**
 * Install a one-time renderer hook that detects a compile failure of the Water
 * addon's reflection program and drives {@link tickWater} to substitute a plain,
 * non-reflective surface for it.
 *
 * Call once, after the renderer exists and before the first frame: the Water
 * program compiles lazily on first render, so the hook must be in place by then.
 * Idempotent, and it chains any `onShaderError` already installed rather than
 * clobbering it.
 */
export function installWaterShaderGuard(renderer: THREE.WebGLRenderer): void {
    if (_shaderGuardInstalled) return;
    _shaderGuardInstalled = true;

    const prior = renderer.debug.onShaderError;
    renderer.debug.onShaderError = (gl, program, glVertex, glFragment) => {
        // Setting this hook suppresses three's own annotated error dump, so
        // surface the driver logs ourselves — they carry the decisive
        // `ERROR: 0:NN:` line, and losing it would leave the next occurrence of
        // this failure undiagnosable.
        const fragSrc = gl.getShaderSource(glFragment) ?? '';
        // `mirrorCoord` / `reflectionSample` are unique to the Water addon's
        // fragment shader, present whether or not _patchShoreShading ran.
        const isWater =
            fragSrc.includes('mirrorCoord') || fragSrc.includes('reflectionSample');
        log.error('shader program failed to compile', {
            material: isWater ? 'MirrorShader (Water)' : 'unknown',
            programLog: gl.getProgramInfoLog(program),
            vertexLog: gl.getShaderInfoLog(glVertex),
            fragmentLog: gl.getShaderInfoLog(glFragment),
        });
        if (isWater) _shaderFailed = true;
        prior?.(gl, program, glVertex, glFragment);
    };
}

/**
 * Replace the failed reflective material on the active Water instance with a
 * plain lit surface. The result still reads as water — semi-transparent, tinted
 * to the preset colour, picking up the sky through the scene's IBL probe —
 * without the mirror pass the broken program was for.
 */
function _applyFallbackMaterial(): void {
    _fallbackApplied = true;
    const water = _instance as unknown as THREE.Mesh | null;
    if (!water) return;

    const failed = water.material as THREE.ShaderMaterial;
    // Free the addon's private mirror render-target texture now: after the swap
    // disposeWaterMesh can no longer reach it through `material.uniforms`.
    const mirror = failed.uniforms?.['mirrorSampler']?.value as
        THREE.Texture | undefined;
    mirror?.dispose();

    water.material = new THREE.MeshStandardMaterial({
        color: _fallbackColor,
        transparent: true,
        opacity: 0.82,
        roughness: 0.15,
        metalness: 0.1,
    });
    // The Water object still drives a mirror render-target pass from its
    // onBeforeRender every frame; with the reflective material gone that pass is
    // pure waste, so silence it.
    (water as unknown as { onBeforeRender: () => void }).onBeforeRender = () => {};
    failed.dispose();
    log.warn('water reflection shader unavailable on this GPU; using non-reflective fallback surface');
}

/**
 * Advance the Water shader clock from the render-loop tick callback.
 * Without this the reflective ripple is static.
 */
export function tickWater(dt: number): void {
    if (!_instance) return;
    // A detected Water-program failure is applied here, on the frame after the
    // renderer hook flags it, so the material swap runs on the render thread's
    // own cadence rather than inside three's error callback.
    if (_shaderFailed && !_fallbackApplied) {
        _applyFallbackMaterial();
        return;
    }
    // The fallback surface is a MeshStandardMaterial with no `time` uniform.
    // Rippling water is large-field motion, frozen with the cloud shadows under
    // reduced motion (WCAG 2.3.3).
    if (_fallbackApplied || prefersReducedMotion()) return;
    const u = _instance.material.uniforms['time'];
    if (u) u.value = (u.value as number) + dt * _sea.timeScale;
}

/**
 * Roughen or calm the water to match the wind. Uniforms only.
 *
 * @param windMps Wind speed, m/s.
 * @param source An accepted operator weather command outranks every later
 *     scenario value for this page session, as it does on the server.
 */
export function setWaterWind(windMps: number, source: 'scenario' | 'operator'): void {
    if (source === 'operator') _operatorWind = true;
    else if (_operatorWind) return;
    _sea = seaStateForWind(windMps);
    if (_instance) _applySeaState(_instance);
}

/**
 * Draw the water as a flood, whose extent the operator has to read, or as open
 * water. Uniforms only, and it survives a rebuild of the mesh.
 */
export function setWaterFlood(flood: boolean): void {
    _flood = flood;
    if (_instance) _applySeaState(_instance);
}

/**
 * Set the mirror render target's edge length, for quality tiers. Applies to the
 * live surface and to every rebuild.
 *
 * @param pixels Positive integer; anything else is ignored.
 */
export function setWaterMirrorResolution(pixels: number): void {
    if (!Number.isInteger(pixels) || pixels <= 0) return;
    _mirrorSize = pixels;
    const mirror = _instance?.material.uniforms?.['mirrorSampler']?.value as
        THREE.Texture | undefined;
    mirror?.renderTarget?.setSize(pixels, pixels);
}

/**
 * Update the sun direction vector on the active water instance.
 */
export function updateWaterSunDirection(sunDir: THREE.Vector3): void {
    // Record canonically first so a not-yet-built (or rebuilt) Water instance
    // still picks up the right glint direction at construction time.
    _sunDir.copy(sunDir).normalize();
    if (_instance) {
        // `?.uniforms` for the same reason disposeWaterMesh has it: once
        // _applyFallbackMaterial has swapped in a MeshStandardMaterial there is
        // no `.uniforms` to index, and indexing `undefined` is a TypeError —
        // thrown here, but out of whichever caller moved the sun. Scene's
        // applyEnvironment has no reason to know water can be in a fallback
        // state, so the guard belongs on this side of the call.
        const u = _instance.material.uniforms?.['sunDirection'];
        if (u) {
            (u.value as THREE.Vector3).copy(_sunDir);
        }
    }
}

/**
 * Clear the active Water reference so {@link tickWater} no longer mutates a
 * disposed instance. Called from the owning terrain's dispose path before a
 * new instance is constructed.
 */
export function disposeWaterMesh(): void {
    // The addon allocates a half-float WebGLRenderTarget for the mirror pass and
    // never exposes it, so the terrain's own dispose sweep — which frees the
    // geometry and material of every mesh it owns — could not reach it, and each
    // preset switch stranded another 512² reflection buffer on the GPU. The
    // texture is reachable through the uniform it is bound to, and disposing it
    // frees the allocation the buffer is actually made of.
    //
    // The framebuffer object itself stays until the renderer is torn down: it is
    // keyed off the render target, and the addon keeps that in a closure with no
    // reference out. Freeing the texture is the part that is worth megabytes.
    // `?.uniforms` guards the fallback case: once _applyFallbackMaterial has
    // swapped in a MeshStandardMaterial (which has no `.uniforms`) it already
    // disposed the mirror texture, so this resolves to undefined and no-ops.
    const mirror = (_instance?.material as THREE.ShaderMaterial | undefined)
        ?.uniforms?.['mirrorSampler']?.value as THREE.Texture | undefined;
    mirror?.dispose();
    _instance = null;
}
