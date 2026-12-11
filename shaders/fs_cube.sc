$input v_normal, v_world, v_tint, v_emission
#include <bgfx_shader.sh>

uniform vec4 u_color;
uniform vec4 u_ambient;
uniform vec4 u_lights[32];
uniform vec4 u_neonLights[16];
uniform vec4 u_neonInfo;
uniform vec4 u_emission;
uniform mat4 u_shadowMatrices[48];
uniform vec4 u_shadowInfo;
uniform vec4 u_shadowTexel;
SAMPLER2D(s_shadow, 0);

float pointAttenuation(float distanceToLight, float range) {
    float falloff = max(1.0 - distanceToLight / range, 0.0);
    return falloff * falloff;
}

int pointFace(vec3 direction) {
    vec3 axis = abs(direction);
    if (axis.x >= axis.y && axis.x >= axis.z) {
        return direction.x >= 0.0 ? 0 : 1;
    }
    if (axis.y >= axis.z) {
        return direction.y >= 0.0 ? 2 : 3;
    }
    return direction.z >= 0.0 ? 4 : 5;
}

float visibility(int face, vec3 world) {
    vec4 clip = mul(u_shadowMatrices[face], vec4(world, 1.0));
    if (clip.w <= 0.0) return 1.0;
    vec3 ndc = clip.xyz / clip.w;
    if (abs(ndc.x) >= 1.0 || abs(ndc.y) >= 1.0 || ndc.z <= 0.0 || ndc.z >= 1.0) return 1.0;
    float columns = u_shadowInfo.x;
    float row = floor(float(face) / columns);
    float column = float(face) - row * columns;
    float ySign = u_shadowInfo.w < 0.0 ? 1.0 : -1.0;
    if (ySign > 0.0) row = u_shadowInfo.y - 1.0 - row;
    vec2 uv = (vec2(column, row) + vec2(ndc.x, ndc.y * ySign) * 0.5 + 0.5) / u_shadowInfo.xy;
    vec2 texel = u_shadowTexel.xy;
    vec2 tileMin = vec2(column, row) / u_shadowInfo.xy + texel * 0.5;
    vec2 tileMax = (vec2(column, row) + 1.0) / u_shadowInfo.xy - texel * 0.5;
    float sum = 0.0;
    for (int y = -1; y <= 1; ++y) {
        for (int x = -1; x <= 1; ++x) {
            vec2 sampleUv = clamp(uv + vec2(float(x), float(y)) * texel, tileMin, tileMax);
            sum += step(ndc.z - u_shadowInfo.z, texture2D(s_shadow, sampleUv).r);
        }
    }
    return sum / 9.0;
}

void main() {
    if (u_color.a < 0.0) {
        gl_FragColor = vec4(u_color.rgb, 1.0);
        return;
    }

    vec3 normal = normalize(v_normal);
    vec3 illumination = u_ambient.rgb;
    float cameraDistance = length(mul(u_view, vec4(v_world, 1.0)).xyz);
    for (int i = 0; i < int(u_ambient.w); ++i) {
        int slot = i * 4;
        vec4 position = u_lights[slot];
        vec4 direction = u_lights[slot + 1];
        vec4 color = u_lights[slot + 2];
        vec4 parameters = u_lights[slot + 3];
        vec3 delta = position.xyz - v_world;
        vec3 incident = -direction.xyz;
        float attenuation = 1.0;
        if (direction.w < 2.0) {
            float distanceToLight = length(delta);
            incident = delta / max(distanceToLight, 0.00001);
            attenuation = pointAttenuation(distanceToLight, position.w);
            if (direction.w > 0.0) {
                float cosine = dot(-incident, direction.xyz);
                attenuation *= smoothstep(parameters.x, mix(parameters.x, 1.0, 0.15), cosine);
            }
        }
        float diffuse = max(dot(normal, incident), 0.0) * attenuation;
        if (diffuse > 0.0 && parameters.y >= 0.0 && cameraDistance <= abs(u_shadowInfo.w)) {
            int face = int(parameters.y);
            if (direction.w == 0.0) face += pointFace(-delta);
            // Offset the receiver by a shadow texel to account for point sampling on sloped surfaces.
            float footprint = parameters.z;
            if (direction.w == 0.0) {
                vec3 axis = abs(delta);
                footprint *= max(axis.x, max(axis.y, axis.z));
            } else if (direction.w == 1.0) {
                footprint *= dot(-delta, direction.xyz);
            }
            diffuse *= visibility(face, v_world + normal * footprint);
        }
        illumination += color.rgb * (diffuse * color.a);
    }
    for (int i = 0; i < int(u_neonInfo.x); ++i) {
        vec4 position = u_neonLights[i * 2];
        vec4 color = u_neonLights[i * 2 + 1];
        vec3 delta = position.xyz - v_world;
        float distanceToLight = length(delta);
        vec3 incident = delta / max(distanceToLight, 0.00001);
        illumination += color.rgb * (color.a * max(dot(normal, incident), 0.0) *
            pointAttenuation(distanceToLight, position.w));
    }
    gl_FragColor = vec4(u_color.rgb * v_tint * (illumination + v_emission + u_emission.x), u_color.a);
}
