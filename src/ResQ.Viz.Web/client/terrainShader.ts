// ResQ Viz - Terrain material shader: biome colour, PBR tiles, cloud shadows
// SPDX-License-Identifier: Apache-2.0
//
// The GLSL spliced into the terrain's MeshStandardMaterial. Kept apart from
// `terrain.ts` so it can be tested against three's own shader source without a
// GL context.

// ── GLSL helpers (shader infrastructure shared by all presets) ────────────────

const GLSL_VARYING = `
varying vec3 vTerrainWorld;
varying vec3 vWorldNormal;
`;

const GLSL_VERT_NORMAL = `
vWorldNormal = normalize(mat3(modelMatrix) * objectNormal);
`;

const GLSL_VERT_WORLDPOS = `
vTerrainWorld = (modelMatrix * vec4(position, 1.0)).xyz;
`;

// Value noise + 4-octave FBM for biome colouring
const GLSL_FRAG_NOISE = `
float _ht(vec2 p) {
    p = fract(p * vec2(127.1, 311.7));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}
float _vn(vec2 p) {
    vec2 i = floor(p); vec2 f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);
    return mix(mix(_ht(i),           _ht(i+vec2(1,0)), u.x),
               mix(_ht(i+vec2(0,1)), _ht(i+vec2(1,1)), u.x), u.y);
}
float _fbm(vec2 p) {
    float v=0.0; float a=0.5;
    for (int k=0;k<4;k++) { v+=a*_vn(p); p*=2.09; a*=0.47; }
    return v;
}
`;

// PBR tier sampling — triplanar avoids UV seams on a 4 km heightfield
// with no UV unwrap. `uTLow` / `uTMid` / `uTHigh` are swapped per preset
// from the module-level `_pbrUniforms` object. Blend weights are computed
// once per fragment and shared across tier fetches; zero-weight tiers
// skip their three reads entirely (presets that duplicate a sampler
// across slots naturally collapse to zero weight via the tier blend).
const GLSL_FRAG_PBR = `
uniform sampler2D uTLow;
uniform sampler2D uTMid;
uniform sampler2D uTHigh;
uniform sampler2D uRLow;
uniform sampler2D uRMid;
uniform sampler2D uRHigh;
uniform sampler2D uNLow;
uniform sampler2D uNMid;
uniform sampler2D uNHigh;
uniform float uTileScale;
uniform bool  uUsePbrTiles;
uniform float uZoneOffset;
uniform float uZoneScale;
uniform vec2  uZoneLowMid;
uniform vec2  uZoneMidHigh;
uniform vec2  uSlopeRocky;
uniform float uNormalStrength;
uniform bool  uAntiTile;
uniform float uBandJitter;
uniform float uDetailScale;
uniform float uDetailNormalStrength;
uniform float uBiomeTint;
uniform bool  uFarAlbedo;
uniform vec3  uTierGain;

// 4-channel hash for the seamless-sampling cell offsets below.
vec4 _hash4(vec2 p) {
    return fract(sin(vec4(
        1.0 + dot(p, vec2(37.0, 17.0)),
        2.0 + dot(p, vec2(11.0, 47.0)),
        3.0 + dot(p, vec2(41.0, 29.0)),
        4.0 + dot(p, vec2(23.0, 31.0)))) * 103.0);
}

// Inigo Quilez seamless non-tiling sampling: a 3×3 gather of the texture at
// per-virtual-cell random offsets, Gaussian-weighted by sub-cell distance so
// neighbouring cells cross-fade with no visible seam. Explicit gradients keep
// mip selection correct across cell borders. ~9× the tap count of a plain
// fetch, so it is gated behind uAntiTile (albedo only — tiling in the normal
// and roughness maps is far less perceptible than in colour).
vec3 _texNoTile(sampler2D tex, vec2 uv) {
    vec2 p = floor(uv);
    vec2 f = fract(uv);
    vec2 ddx = dFdx(uv);
    vec2 ddy = dFdy(uv);
    vec3 va = vec3(0.0);
    float wsum = 0.0;
    for (int j = -1; j <= 1; j++)
    for (int i = -1; i <= 1; i++) {
        vec2 g = vec2(float(i), float(j));
        vec4 o = _hash4(p + g);
        vec2 r = g - f + o.xy;
        float w = exp(-5.0 * dot(r, r));
        va   += w * textureGrad(tex, uv + o.zw, ddx, ddy).rgb;
        wsum += w;
    }
    return va / wsum;
}

vec3 _triplanarNoTile(sampler2D tex, vec3 wp, vec3 blend, float scale) {
    vec3 x = _texNoTile(tex, wp.yz * scale);
    vec3 y = _texNoTile(tex, wp.xz * scale);
    vec3 z = _texNoTile(tex, wp.xy * scale);
    return x * blend.x + y * blend.y + z * blend.z;
}

vec3 _triplanar(sampler2D tex, vec3 wp, vec3 blend, float scale) {
    vec3 x = texture2D(tex, wp.yz * scale).rgb;
    vec3 y = texture2D(tex, wp.xz * scale).rgb;
    vec3 z = texture2D(tex, wp.xy * scale).rgb;
    return x * blend.x + y * blend.y + z * blend.z;
}

float _triplanarR(sampler2D tex, vec3 wp, vec3 blend, float scale) {
    float x = texture2D(tex, wp.yz * scale).r;
    float y = texture2D(tex, wp.xz * scale).r;
    float z = texture2D(tex, wp.xy * scale).r;
    return x * blend.x + y * blend.y + z * blend.z;
}

// Shared weight computation used by both _pbrBiome (albedo) and
// _pbrRoughness. Returns (wLow, wMid, wHigh) packed into a vec3 plus
// the triplanar blend weights via the out param. The six smoothsteps
// are duplicated across the two consumers (one call per fragment shader
// chunk — _pbrBiome in <color_fragment>, _pbrRoughness in
// <roughnessmap_fragment>); they live in different GLSL scopes so
// there's no easy way to share locals across chunks. Measured cost is
// ~12M smoothstep evaluations per frame at 1080p — trivial for modern
// GPUs.
vec3 _pbrTierWeights(vec3 wp, vec3 wn, out vec3 blend) {
    blend = abs(wn);
    blend = max(blend - 0.2, 0.0);
    blend /= max(blend.x + blend.y + blend.z, 1e-4);

    // Noise-perturbed zone — dissolves the straight grass/rock/snow interfaces
    // into organic transitions. Two octaves (a fine ripple + a broad drift)
    // scaled by uBandJitter so the bands wander instead of reading as painted
    // contour lines. The slope→rocky edge is jittered by the fine octave too,
    // so cliff/scree boundaries break up rather than following an iso-slope.
    float nFine  = _fbm(wp.xz * 0.035)        - 0.5;
    float nBroad = _fbm(wp.xz * 0.011 + 17.3) - 0.5;
    float jitter = (nFine * 0.12 + nBroad * 0.18) * uBandJitter;
    float zone     = clamp((wp.y + uZoneOffset) / uZoneScale + jitter, 0.0, 1.0);
    float flatness = clamp(wn.y + nFine * 0.06 * uBandJitter, 0.0, 1.0);
    float rocky    = smoothstep(uSlopeRocky.x, uSlopeRocky.y, flatness);

    float midBlend  = smoothstep(uZoneLowMid.x,  uZoneLowMid.y,  zone);
    float highBlend = smoothstep(uZoneMidHigh.x, uZoneMidHigh.y, zone);

    // Tier weights — (midBlend - highBlend) formulation guarantees
    // wLow+wMid+wHigh = 1 even if lowMid/midHigh smoothstep ranges
    // overlap. Rocky bias stays as an additive-mixed factor.
    float wHigh = highBlend * (1.0 - rocky);
    float wMid  = (midBlend - highBlend) * (1.0 - rocky) + rocky;
    float wLow  = (1.0 - midBlend) * (1.0 - rocky);
    return vec3(wLow, wMid, wHigh);
}

vec3 _pbrBiome(vec3 wp, vec3 wn, float tile) {
    vec3 blend;
    vec3 w = _pbrTierWeights(wp, wn, blend);
    vec3 c = vec3(0.0);
    // Bend the lookup by a few metres so the tiles' rows stop lining up into
    // stripes that run across the whole map. Albedo only, high tier only.
    vec3 ap = wp;
    if (uFarAlbedo) {
        ap.xz += (vec2(_vn(wp.xz * 0.021), _vn(wp.xz * 0.021 + 31.7)) - 0.5) * 14.0;
    }
    // Albedo weights carry each slot's gain; roughness and normals do not.
    vec3 g = w * uTierGain;
    if (uAntiTile) {
        if (w.x > 0.0) c += _triplanarNoTile(uTLow,  ap, blend, tile) * g.x;
        if (w.y > 0.0) c += _triplanarNoTile(uTMid,  ap, blend, tile) * g.y;
        if (w.z > 0.0) c += _triplanarNoTile(uTHigh, ap, blend, tile) * g.z;
    } else {
        if (w.x > 0.0) c += _triplanar(uTLow,  ap, blend, tile) * g.x;
        if (w.y > 0.0) c += _triplanar(uTMid,  ap, blend, tile) * g.y;
        if (w.z > 0.0) c += _triplanar(uTHigh, ap, blend, tile) * g.z;
    }

    // Second albedo scale, TOP plane only: the same tiles again, rotated and
    // about four times larger, cross-faded unevenly so the ~20 m repeat stops
    // reading as stripes across flat ground. One tap per weighted tier.
    if (uFarAlbedo) {
        vec2 farUv = mat2(0.799, 0.602, -0.602, 0.799) * ap.xz * tile * 0.27;
        vec3 far = vec3(0.0);
        if (w.x > 0.0) far += texture2D(uTLow,  farUv).rgb * g.x;
        if (w.y > 0.0) far += texture2D(uTMid,  farUv).rgb * g.y;
        if (w.z > 0.0) far += texture2D(uTHigh, farUv).rgb * g.z;
        c = mix(c, far, blend.y * (0.3 + 0.45 * _vn(wp.xz * 0.023)));
    }

    // Macro-scale anti-tile break-up. The per-tier textures tile every
    // ~20 m world — at fly altitude you see the same speckle repeat
    // every few metres. Multiply by a low-frequency FBM so each tile
    // instance gets a unique luminance dip/boost.
    float macro = _fbm(wp.xz * 0.0018);
    c *= 0.78 + macro * 0.44;
    return c;
}

// The preset's colour at the tile's luminance: the biome says what the ground
// is (red sandstone, dune sand, beach, snow), the tile supplies the grain.
// Keeping the tile's luminance leaves the scene's exposure and the contrast
// against assets where they were.
vec3 _pbrTint(vec3 tileColor, vec3 biomeColor) {
    const vec3 LUMA = vec3(0.2126, 0.7152, 0.0722);
    vec3 hue = biomeColor * (dot(tileColor, LUMA) / max(dot(biomeColor, LUMA), 0.02));
    return mix(tileColor, hue, uBiomeTint);
}

float _pbrRoughness(vec3 wp, vec3 wn, float tile) {
    vec3 blend;
    vec3 w = _pbrTierWeights(wp, wn, blend);
    float r = 0.0;
    if (w.x > 0.0) r += _triplanarR(uRLow,  wp, blend, tile) * w.x;
    if (w.y > 0.0) r += _triplanarR(uRMid,  wp, blend, tile) * w.y;
    if (w.z > 0.0) r += _triplanarR(uRHigh, wp, blend, tile) * w.z;
    return r;
}

// Proper triplanar tangent-space normal mapping. Each projection plane's
// normal sample is interpreted in that plane's tangent frame, rotated into
// world space via the canonical per-plane swizzle, scaled by the user
// strength, its axis component signed by the face, then blended by the
// triplanar weights. Unlike the prior
// Y-up-only UDN approximation, this formulation works correctly on cliff
// faces — which is the whole reason triplanar mapping exists.
//
// Per-plane TS → world swizzle:
//   X-plane (UV = wp.yz): TS.(x,y,z) → world.(y, z, x)
//   Y-plane (UV = wp.xz): TS.(x,y,z) → world.(x, z, y)
//   Z-plane (UV = wp.xy): TS identity
//
// Nine texture reads (3 tiers × 3 planes) — same cost as the prior
// implementation; the difference is correctness on non-Y-up surfaces.
vec3 _pbrNormalWS(vec3 wp, vec3 wn, float tile, vec3 blend, vec3 w, float strength) {
    vec2 uvX = wp.yz * tile;
    vec2 uvY = wp.xz * tile;
    vec2 uvZ = wp.xy * tile;

    // Per-tier TS samples, tier-weighted in tangent space.
    vec3 nxLo = texture2D(uNLow,  uvX).xyz * 2.0 - 1.0;
    vec3 nxMi = texture2D(uNMid,  uvX).xyz * 2.0 - 1.0;
    vec3 nxHi = texture2D(uNHigh, uvX).xyz * 2.0 - 1.0;
    vec3 nx = nxLo * w.x + nxMi * w.y + nxHi * w.z;

    vec3 nyLo = texture2D(uNLow,  uvY).xyz * 2.0 - 1.0;
    vec3 nyMi = texture2D(uNMid,  uvY).xyz * 2.0 - 1.0;
    vec3 nyHi = texture2D(uNHigh, uvY).xyz * 2.0 - 1.0;
    vec3 ny = nyLo * w.x + nyMi * w.y + nyHi * w.z;

    vec3 nzLo = texture2D(uNLow,  uvZ).xyz * 2.0 - 1.0;
    vec3 nzMi = texture2D(uNMid,  uvZ).xyz * 2.0 - 1.0;
    vec3 nzHi = texture2D(uNHigh, uvZ).xyz * 2.0 - 1.0;
    vec3 nz = nzLo * w.x + nzMi * w.y + nzHi * w.z;

    // Scale tangent-plane deflection by user strength, then point only the
    // axis component out of the face. The other two follow the projection UVs,
    // which do not mirror, so negating them would turn bumps into dents on the
    // -X and -Z slopes.
    nx.xy *= strength;  nx.z *= sign(wn.x);
    ny.xy *= strength;  ny.z *= sign(wn.y);
    nz.xy *= strength;  nz.z *= sign(wn.z);

    // Swizzle each plane's TS normal into world space and blend by the
    // triplanar weights. Sum(blend) = 1 so the resulting vector carries
    // the geometric-normal contribution plus perturbation; one normalize
    // at the end is sufficient.
    vec3 result = normalize(
          blend.x * vec3(nx.z, nx.x, nx.y)
        + blend.y * vec3(ny.x, ny.z, ny.y)
        + blend.z * vec3(nz.x, nz.y, nz.z)
    );

    // High-frequency detail layer — re-sample the tier normals at a much
    // finer tile (uDetailScale × base) from the top-down plane and nudge the
    // base normal's horizontal components. Reads as surface grain on the
    // mostly-flat ground (where the Y plane dominates) without a second
    // obvious tile. One extra plane (3 taps) rather than a full 9.
    if (uDetailNormalStrength > 0.0) {
        vec2 duv = wp.xz * tile * uDetailScale;
        vec3 dLo = texture2D(uNLow,  duv).xyz * 2.0 - 1.0;
        vec3 dMi = texture2D(uNMid,  duv).xyz * 2.0 - 1.0;
        vec3 dHi = texture2D(uNHigh, duv).xyz * 2.0 - 1.0;
        vec3 dn  = dLo * w.x + dMi * w.y + dHi * w.z;
        result = normalize(result + vec3(dn.x, 0.0, dn.y) * uDetailNormalStrength);
    }
    return result;
}
`;

// Runtime override: when uUsePbrTiles is true, the preset's constant colour in
// `diffuseColor` becomes the tint of the sampled tiles. Appended inside each
// biome's closing brace. `_bandShade` carries luminance detail a preset wants
// kept (canyon strata), which the tint alone would drop.
const GLSL_FRAG_PBR_OVERRIDE = `
    if (uUsePbrTiles) {
        diffuseColor.rgb = _pbrTint(
            _pbrBiome(vTerrainWorld, vWorldNormal, uTileScale), diffuseColor.rgb) * _bandShade;
    }
`;

// Drifting cloud shadows. A low-frequency scrolling FBM field defines where
// clouds sit; the terrain diffuse is darkened under them. Runs after the biome
// / PBR colour is chosen (constant-color OR textured) so both paths get it.
// `_fbm` comes from GLSL_FRAG_NOISE, `vTerrainWorld` from the vertex stage.
const GLSL_FRAG_CLOUD = `
uniform float uCloudTime;
uniform float uCloudCover;
uniform vec2  uCloudWind;

float _cloudShadow(vec2 xz) {
    vec2 p = xz * 0.00085 + uCloudWind * uCloudTime;
    float n = _fbm(p) * 0.62 + _fbm(p * 2.3 + 5.0) * 0.38;   // soft cloud field
    // uCloudCover both lowers the threshold (more sky in shadow) and deepens it.
    float shadow = smoothstep(0.62 - uCloudCover * 0.34, 0.80, n);
    return 1.0 - shadow * (0.15 + uCloudCover * 0.55);        // 1 = full sun
}
`;

// Applied inside each biome block after the PBR override — unconditional so the
// constant-color fallback is shadowed too.
const GLSL_FRAG_CLOUD_APPLY = `
    diffuseColor.rgb *= _cloudShadow(vTerrainWorld.xz);
`;

// Ground takes this share of the sky probe's light. The probe is all sky, and
// at the strength that suits vehicles it outweighs the sun on flat ground,
// washing every biome to blue-grey. A material's `envMapIntensity` cannot say
// this: with `scene.environment` three overrides it with the scene's value.
const GLSL_FRAG_IBL_SHARE = `
#ifdef USE_ENVMAP
    iblIrradiance *= 0.5;
    radiance *= 0.5;
#endif
`;

/** The parts of a `WebGLProgramParametersWithUniforms` this module rewrites. */
export interface PatchableShader {
    vertexShader: string;
    fragmentShader: string;
}

/**
 * Splice the terrain GLSL into a standard-material shader.
 *
 * @param shader Shader source to rewrite in place (three's `onBeforeCompile`).
 * @param glslBiome The active preset's `{ ... }` block that writes `diffuseColor`.
 */
export function patchTerrainShader(shader: PatchableShader, glslBiome: string): void {
    // The PBR override goes inside the biome block's closing brace, where the
    // preset's own colour is still in `diffuseColor`.
    const biomeGlsl = glslBiome.replace(
        /}\s*$/,
        `${GLSL_FRAG_PBR_OVERRIDE}\n${GLSL_FRAG_CLOUD_APPLY}\n}`,
    );

    shader.vertexShader = shader.vertexShader.replace(
        '#include <common>',
        `#include <common>\n${GLSL_VARYING}`,
    );
    shader.vertexShader = shader.vertexShader.replace(
        '#include <beginnormal_vertex>',
        `#include <beginnormal_vertex>\n${GLSL_VERT_NORMAL}`,
    );
    shader.vertexShader = shader.vertexShader.replace(
        '#include <begin_vertex>',
        `#include <begin_vertex>\n${GLSL_VERT_WORLDPOS}`,
    );
    shader.fragmentShader = shader.fragmentShader.replace(
        '#include <common>',
        `#include <common>\n${GLSL_VARYING}\n${GLSL_FRAG_NOISE}\n${GLSL_FRAG_PBR}\n${GLSL_FRAG_CLOUD}`,
    );
    shader.fragmentShader = shader.fragmentShader.replace(
        '#include <color_fragment>',
        `float _bandShade = 1.0;\n${biomeGlsl}`,
    );
    // Override roughness — when PBR tiles are active, sample the
    // per-tier roughness maps instead of the material's scalar.
    // The default chunk sets `roughnessFactor = roughness`; we
    // overwrite after so specular falloff varies with the terrain.
    shader.fragmentShader = shader.fragmentShader.replace(
        '#include <roughnessmap_fragment>',
        `#include <roughnessmap_fragment>
        if (uUsePbrTiles) {
            roughnessFactor = _pbrRoughness(vTerrainWorld, vWorldNormal, uTileScale);
        }`,
    );
    shader.fragmentShader = shader.fragmentShader.replace(
        '#include <lights_fragment_maps>',
        `#include <lights_fragment_maps>\n${GLSL_FRAG_IBL_SHARE}`,
    );
    // Perturb the shading normal from the tier normal maps when
    // PBR is active. `normal` is set by the default normal chunk;
    // we overwrite with our triplanar-derived world-space normal.
    shader.fragmentShader = shader.fragmentShader.replace(
        '#include <normal_fragment_maps>',
        `#include <normal_fragment_maps>
        if (uUsePbrTiles) {
            vec3 _nBlend;
            vec3 _nW = _pbrTierWeights(vTerrainWorld, vWorldNormal, _nBlend);
            // three lights in VIEW space; the triplanar result is world space.
            normal = normalize(mat3(viewMatrix) * _pbrNormalWS(
                vTerrainWorld, vWorldNormal, uTileScale, _nBlend, _nW, uNormalStrength));
        }`,
    );
}
