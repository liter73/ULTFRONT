shader_type spatial;
render_mode diffuse_burley, specular_schlick_ggx;

varying vec3 location;
varying vec3 pigment;

float hash(vec3 p) {
    p = fract(p * vec3(0.1031,0.1030,0.0973));
    p += dot(p,p.yzx+33.33);
    return fract((p.x+p.y)*p.z);
}

float field(vec3 p) {
    vec3 b = floor(p);
    vec3 f = fract(p);
    f = f*f*(3.0-2.0*f);
    vec3 x = vec3(1.,0.,0.);
    vec3 y = x.zxy;
    vec3 z = x.yzx;
    return mix(mix(mix(hash(b),hash(b+x),f.x),mix(hash(b+y),hash(b+x+y),f.x),f.y),
               mix(mix(hash(b+z),hash(b+x+z),f.x),mix(hash(b+y+z),hash(b+x+y+z),f.x),f.y),f.z);
}

void vertex() {
    location = VERTEX;
    pigment = pow(COLOR.rgb,vec3(2.2));
}

void fragment() {
    float water = smoothstep(0.018,0.08,pigment.b-pigment.r) * (1.-smoothstep(.15,.55,pigment.r));
    float detail = field(location*.56)*.49 + field(location*2.35)*.33 + field(location*9.)*.18;
    float zoom = 1.-smoothstep(.5,4.,length(fwidth(location)));
    vec3 base = pigment * (1.0+(detail-.5)*zoom*mix(.72,.18,water));
    float rim = pow(1.-clamp(dot(NORMAL,VIEW),0.,1.),4.);
    EMISSION = vec3(.12,.34,.53)*rim*.64;
    ALBEDO = base;
    ROUGHNESS = mix(.94,.38,water);
    SPECULAR = mix(.12,.36,water);
}
