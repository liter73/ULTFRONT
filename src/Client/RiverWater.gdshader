shader_type spatial;
render_mode cull_disabled;
uniform sampler2D hydrology : filter_nearest, repeat_disable;
varying vec3 site;
varying float water;
void vertex(){
    vec4 flow=textureLod(hydrology,UV,0.);
    vec3 radial=normalize(VERTEX);
    VERTEX+=NORMAL*UV2.x*(flow.r-1.)+radial*UV2.y*(flow.g-1.);
    NORMAL=radial;
    site=VERTEX;
    water=COLOR.b>COLOR.r ? 1.:0.;
}
void fragment(){
    float ripple=sin(dot(site,vec3(19.2,12.5,-8.7))+TIME*1.3)
                *sin(dot(site,vec3(-7.,21.,13.))+TIME*.83);
    float zoom=1.-smoothstep(.04,.5,length(fwidth(site)));
    ALBEDO=pow(COLOR.rgb,vec3(2.0))*(1.+.14*ripple*zoom*water);
    NORMAL=normalize(NORMAL+.16*water*zoom*ripple*normalize(vec3(.8,.3,.2)));
    ROUGHNESS=mix(.92,.28,water);
    SPECULAR=mix(.15,.43,water);
}
