shader_type spatial;
render_mode cull_back, depth_draw_never, shadows_disabled;
uniform sampler2D hydrology : filter_nearest, repeat_disable;
varying float cloud;
varying vec3 place;
void vertex(){
    vec4 column=textureLod(hydrology,UV,0.);
    cloud=column.r;
    place=VERTEX;
}
void fragment(){
    float distance_fade=smoothstep(55.,145.,length(VERTEX));
    float texture_scale=dot(sin(place*.14+sin(place.zxy*.067)),vec3(.18));
    float optical_depth=max(0.,cloud)*(1.+texture_scale);
    ALPHA=distance_fade*.76*(1.-exp(-optical_depth*3.));
    ALBEDO=mix(vec3(.58,.65,.70),vec3(.94,.97,.99),clamp(optical_depth,0.,1.));
    ROUGHNESS=1.;
}
