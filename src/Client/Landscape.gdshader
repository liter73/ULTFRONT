shader_type spatial;
render_mode diffuse_burley, specular_schlick_ggx;

varying vec3 location;
varying vec3 pigment;
varying float coast;
uniform sampler2D hydrology : filter_nearest, repeat_disable;
varying float lake_mask;
varying float lake_depth;
varying float slope;
uniform vec3 patch_center;
uniform float patch_radius=0.;
uniform bool detail_patch=false;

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
    lake_mask=UV2.x;
    float delta=textureLod(hydrology,UV,0.).r;
    lake_depth=UV2.y+delta;
    VERTEX+=normalize(VERTEX)*UV2.x*.0021*(max(0.,lake_depth)-max(0.,UV2.y));
    slope=1.-clamp(dot(normalize(VERTEX),NORMAL),0.,1.);
    location = VERTEX;
    coast = COLOR.a;
    pigment = pow(COLOR.rgb,vec3(2.2));
}

void fragment() {
    if(patch_radius>0. && (distance(normalize(location),patch_center)<patch_radius)!=detail_patch) discard;
    float water = smoothstep(0.018,0.08,pigment.b-pigment.r) * (1.-smoothstep(.15,.55,pigment.r));
    float detail = field(location*.56)*.49 + field(location*2.35)*.33 + field(location*9.)*.18;
    float zoom = 1.-smoothstep(.5,4.,length(fwidth(location)));
    vec3 base = pigment * (1.0+(detail-.5)*zoom*mix(.72,.18,water));
    float level = coast + (detail-.5)*.11;
    float aa = max(.012,fwidth(level));
    float shore = smoothstep(.5-aa,.5+aa,level);
    vec3 shallow = mix(vec3(.026,.21,.29),vec3(.69,.55,.31),shore);
    base = mix(base,shallow,1.-smoothstep(.015,.23,abs(level-.5)));
    float rim = pow(1.-clamp(dot(NORMAL,VIEW),0.,1.),4.);
    EMISSION = vec3(.12,.34,.53)*rim*.64;
    float ridges=abs(2.*field(location*1.8)-1.);
    vec3 rock=mix(vec3(.094,.082,.065),vec3(.38,.34,.29),ridges);
    base=mix(base,rock,smoothstep(.002,.055,slope)*.78*(1.-water));
    float inland=smoothstep(.2,.8,lake_mask);
    float wet=smoothstep(-.4,.4,lake_depth);
    base=mix(base,mix(base,mix(vec3(.025,.20,.205),vec3(.009,.055,.092),smoothstep(.1,22.,lake_depth)),wet),inland);
    water=max(water,inland*wet);
    water*=smoothstep(.0,.45,1.-coast)+inland*(1.-smoothstep(.0,.45,1.-coast));
    float wave=sin(dot(location,vec3(8.7,-9.6,5.3))+TIME)*sin(dot(location,vec3(3.2,7.8,11.1))+TIME*1.4);
    float bump=mix((ridges+detail)*.095,wave*.0025,water)*zoom;
    vec3 dx=dFdx(VERTEX),dy=dFdy(VERTEX);
    vec3 r1=cross(dy,NORMAL),r2=cross(NORMAL,dx);
    float det=dot(dx,r1);
    NORMAL=normalize(max(abs(det),.0000001)*NORMAL-sign(det)*(dFdx(bump)*r1+dFdy(bump)*r2));
    ALBEDO = base*mix(.8,1.14,detail);

    ROUGHNESS = mix(.94,.50,clamp(water,0.,1.));
    SPECULAR = mix(.12,.36,water);
}
