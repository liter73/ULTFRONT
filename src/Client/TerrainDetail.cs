using Godot;
using System;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

public sealed partial class Globe
{
    private ShaderMaterial groundMaterial=null!;
    private MeshInstance3D? closeTerrain;
    private Vector3 patchCenter,patchEast,patchNorth;
    private float patchHalfSize;
    private const int Subdivisions=96;
    private Vector3[]? patchVertices;

    private void HideDetail()
    {
        if(closeTerrain==null) return;
        closeTerrain.Visible=false;
        groundMaterial.SetShaderParameter("patch_radius",0f);
        patchVertices=null;
    }

    public void Detail(Vector3 focus,float height)
    {
        if(source==null || height>24) { HideDetail(); return; }
        float extent=7f/grid.Size;
        if(patchVertices!=null && focus.DistanceTo(patchCenter)<extent*.34f) return;
        patchCenter=focus.Normalized();patchHalfSize=extent;
        Vector3 axis=Mathf.Abs(focus.Y)<.95f ? Vector3.Up : Vector3.Right;
        patchEast=axis.Cross(patchCenter).Normalized();
        patchNorth=patchCenter.Cross(patchEast);
        int width=Subdivisions+1;
        var pos=new Vector3[width*width]; var norm=new Vector3[pos.Length];
        var colors=new Color[pos.Length];var uv=new Vector2[pos.Length];var bands=new Vector2[pos.Length];
        var indices=new int[Subdivisions*Subdivisions*6];
        var net=source.Waterways;
        for(int y=0;y<width;y++)
        for(int x=0;x<width;x++)
        {
            float u=(2f*x/Subdivisions-1)*extent,v=(2f*y/Subdivisions-1)*extent;
            var d=(patchCenter+patchEast*u+patchNorth*v).Normalized();
            var dir=ColonyView.ToDir(d);
            var s=source.At(dir);
            int i=net.Grid.CellOf(dir),l=net.LakeIds[i];
            if(l>=0) { uv[y*width+x]=WaterUv(visibleReaches.Length+l); bands[y*width+x]=new(1,(float)(net.Level[i]-source.Ground(dir))); }
            float blend=1-Mathf.SmoothStep(extent*.65f,extent*.85f,d.DistanceTo(patchCenter));
            // Preserve registration with the draped water geometry in its host cell.
            if(net.Visible(i)) blend=0;
            float r=Mathf.Lerp(BaseRadius(dir),radius+Math.Clamp(s.Elevation*.0021f,0,20f),blend);
            int k=y*width+x;
            pos[k]=d*r;
            colors[k]=TerrainColor(s.Zone==Biome.Lake ? source.Raw(dir) : s) with { A=Mathf.Clamp(.5f+s.Elevation/512f,0,1) };
            if(x==Subdivisions || y==Subdivisions) continue;
            int t=(y*Subdivisions+x)*6;
            indices[t]=k;indices[t+1]=k+width+1;indices[t+2]=k+1;
            indices[t+3]=k;indices[t+4]=k+width;indices[t+5]=k+width+1;
        }
        for(int y=0;y<width;y++)
        for(int x=0;x<width;x++)
        {
            int k=y*width+x;
            norm[k]=(pos[k+(x<Subdivisions?1:0)]-pos[k-(x>0?1:0)]).Cross(
                pos[k+(y<Subdivisions?width:0)]-pos[k-(y>0?width:0)]).Normalized();
        }
        if(closeTerrain==null)
        {
            var material=(ShaderMaterial)groundMaterial.Duplicate();
            material.SetShaderParameter("detail_patch",true);
            closeTerrain=new MeshInstance3D { Name="LocalRelief",MaterialOverride=material };
            root.AddChild(closeTerrain);
        }
        var detailMaterial=(ShaderMaterial)closeTerrain.MaterialOverride;
        foreach(var m in new[]{groundMaterial,detailMaterial})
        {
            m.SetShaderParameter("patch_center",patchCenter);
            m.SetShaderParameter("patch_radius",extent*.89f);
        }
        closeTerrain.Mesh=MeshOf(pos,colors,norm,indices,uv,bands);
        closeTerrain.Visible=true; patchVertices=pos;
    }

    public float RadiusAt(Dir dir)
    {
        float surface=LocalRadius(dir);
        if(source==null || activeFrame==null) return surface;
        var water=source.Waterways;
        int cell=water.Grid.CellOf(dir);
        if(!water.Lake(cell)) return surface;
        double floor=source.Ground(dir);
        return surface+(float)((Math.Max(floor,water.LakeLevel(cell,activeFrame))-Math.Max(floor,water.Level[cell]))*.0021);
    }

    private float LocalRadius(Dir dir)
    {
        if(patchVertices==null) return BaseRadius(dir);
        var d=ColonyView.ToGodot(dir);
        if(d.DistanceTo(patchCenter)>=patchHalfSize*.89f) return BaseRadius(dir);
        float denom=d.Dot(patchCenter)*patchHalfSize;
        float x=(1+d.Dot(patchEast)/denom)*Subdivisions*.5f;
        float y=(1+d.Dot(patchNorth)/denom)*Subdivisions*.5f;
        int col=(int)x,row=(int)y,w=Subdivisions+1,k=row*w+col;
        var a=patchVertices[k];var c=patchVertices[k+w+1];
        var b=x-col>y-row ? patchVertices[k+1] : patchVertices[k+w];
        var normal=(b-a).Cross(c-a);
        return normal.Dot(a)/normal.Dot(d);
    }
}
