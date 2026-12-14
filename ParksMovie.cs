using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Game;
using Game.Modding;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Video;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using SimTransform = Game.Objects.Transform;

namespace ParksMovie {
  public sealed class Mod : IMod {
    internal static string PackageDirectory { get; private set; }

    internal static string ResolveMovie() {
      string local=Path.Combine(Application.persistentDataPath,"Mods","ParksMovie","Movie.mp4");
      if(File.Exists(local)) return local;
      if(!string.IsNullOrEmpty(PackageDirectory)) {
        string packaged=Path.Combine(PackageDirectory,"Movie.mp4");
        if(File.Exists(packaged)) return packaged;
      }
      string assemblyDirectory=Path.GetDirectoryName(typeof(Mod).Assembly.Location);
      if(!string.IsNullOrEmpty(assemblyDirectory)) {
        string alongsideAssembly=Path.Combine(assemblyDirectory,"Movie.mp4");
        if(File.Exists(alongsideAssembly)) return alongsideAssembly;
      }
      return local;
    }
    public void OnLoad(UpdateSystem updates) {
      try {
        Colossal.IO.AssetDatabase.ExecutableAsset asset;
        if(Game.SceneFlow.GameManager.instance.modManager.TryGetExecutableAsset(this,out asset)
            && !string.IsNullOrEmpty(asset.path))
          PackageDirectory=Path.GetDirectoryName(asset.path);
        else
          PackageDirectory=Path.GetDirectoryName(typeof(Mod).Assembly.Location);
      } catch(Exception error) {
        Debug.LogWarning("[ParksMovie] Could not resolve package folder: "+error.GetType().Name);
      }
      updates.UpdateAt<ScreenSystem>(SystemUpdatePhase.Rendering);
      updates.UpdateAt<FenceFinishSystem>(SystemUpdatePhase.Modification3);
      Debug.Log("[ParksMovie] Screen highlight diffusion and subdivided soft projector beam loaded");
    }
    public void OnDispose() {}
  }

  public sealed class ScreenSystem : GameSystemBase {
    const int Width=256, Height=144;
    EntityQuery screens;
    PrefabSystem prefabs;
    MethodInfo queryRefs, queryTransforms;
    readonly Dictionary<Entity, GameObject> panels = new Dictionary<Entity, GameObject>();
    readonly HashSet<Entity> current = new HashSet<Entity>();
    readonly List<Entity> expired = new List<Entity>();
    readonly Color32[] pixels = new Color32[Width*Height];
    Material material;
    Mesh panel;
    Texture2D texture;
    RenderTexture videoTexture;
    RenderTexture projectionSample;
    readonly List<MeshRenderer> beamRenderers=new List<MeshRenderer>();
    Material beamMaterial;
    Texture2D beamTexture;
    Mesh beamMesh;
    Color sceneColor=new Color(0.88f,0.92f,1f);
    float sceneBrightness=0.72f;
    float nextProjectionSample,nextLightUpdate;
    bool projectionReadPending,projectionSamplingFailed,screenDestroyed;
    Vector3 screenMinimum,screenMaximum;
    GameObject playerObject;
    AudioSource screenAudio;
    float nextAudioUpdate;
    bool videoReady;
    float nextScan, nextFrame;
    Entity screenPrefab=Entity.Null;
    Entity speakerPrefab=Entity.Null;
    readonly List<Vector3> speakerPositions=new List<Vector3>();
    int lastSpeakerCount=-1;

    protected override void OnCreate() {
      base.OnCreate();
      foreach(var method in typeof(EntityManager).GetMethods()) {
        var args=method.GetParameters();
        if(method.Name=="GetComponentData" && method.IsGenericMethodDefinition && args.Length==1 && args[0].ParameterType==typeof(Entity))
          queryTransforms=method.MakeGenericMethod(typeof(SimTransform));
      }
      screens=GetEntityQuery(ComponentType.ReadOnly<Game.Objects.Static>(),ComponentType.Exclude<Game.Objects.Tree>(),ComponentType.Exclude<Game.Buildings.Building>(),ComponentType.ReadOnly<PrefabRef>(),ComponentType.ReadOnly<SimTransform>(),
        ComponentType.Exclude<Game.Tools.Temp>(),ComponentType.Exclude<Game.Common.Deleted>());
      prefabs=World.GetOrCreateSystemManaged<PrefabSystem>();
      foreach(var m in typeof(EntityQuery).GetMethods()) {
        if(m.Name!="ToComponentDataArray" || m.GetParameters().Length!=1) continue;
        queryRefs=m.MakeGenericMethod(typeof(PrefabRef));
        
      }
    }

    protected override void OnUpdate() {
      float now=Time.realtimeSinceStartup;
      if(now>=nextScan) { nextScan=now+2f; Scan(); }
      if(screenAudio!=null && now>=nextAudioUpdate) {
        nextAudioUpdate=now+0.15f;
        PositionScreenAudio();
      }
      if(panels.Count>0 && videoReady) UpdateProjectionLight(now);
      OrientProjectorBeams();
      if(panels.Count==0 || videoReady || now<nextFrame) return;
      nextFrame=now+1f/20f;
      DrawFilm(now);
    }

    void Scan() {
      if(screenPrefab!=Entity.Null && !EntityManager.Exists(screenPrefab)) screenPrefab=Entity.Null;
      if(speakerPrefab!=Entity.Null && !EntityManager.Exists(speakerPrefab)) speakerPrefab=Entity.Null;
      current.Clear();
      speakerPositions.Clear();
      // Only instances of the exact customized projection-screen prop.
      var alloc = new object[]{(AllocatorManager.AllocatorHandle)Allocator.Temp};
      using(var entities=screens.ToEntityArray(Allocator.Temp))
      using(var refs=(NativeArray<PrefabRef>)queryRefs.Invoke(screens,alloc))
       {
        Entity lastPrefab=Entity.Null;
        bool isScreen=false,isSpeaker=false;
        for(int i=0;i<entities.Length;i++) {
          Entity e=entities[i];
          var reference=refs[i];
          if(lastPrefab!=reference.m_Prefab) {
            lastPrefab=reference.m_Prefab;
            isScreen=(screenPrefab!=Entity.Null && screenPrefab==lastPrefab) || (screenPrefab==Entity.Null && prefabs.GetPrefabName(lastPrefab)=="DriveInScreenV10_CS2");
            if(isScreen) screenPrefab=lastPrefab;
            isSpeaker=(speakerPrefab!=Entity.Null && speakerPrefab==lastPrefab)
              || (speakerPrefab==Entity.Null && prefabs.GetPrefabName(lastPrefab)=="DriveInSpeakerV7_CS2");
            if(isSpeaker) speakerPrefab=lastPrefab;
          }
          if(isSpeaker) {
            var speakerPose=(SimTransform)queryTransforms.Invoke(EntityManager,new object[]{e});
            var p=speakerPose.m_Position;
            speakerPositions.Add(new Vector3(p.x,p.y+0.9f,p.z));
            continue;
          }
          if(!isScreen) continue;
          GameObject obj;
          if(!panels.TryGetValue(e,out obj)) {
            StaticObjectPrefab asset;
            if(!prefabs.TryGetPrefab<StaticObjectPrefab>(reference,out asset)) continue;
            if(panel==null && !Prepare(asset)) continue;
            obj=new GameObject("Parks Drive-In movie screen");
            obj.AddComponent<MeshFilter>().sharedMesh=panel;
            var renderer=obj.AddComponent<MeshRenderer>();
            renderer.sharedMaterial=material;
            renderer.shadowCastingMode=UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows=false;
            panels.Add(e,obj);
            try { AttachProjectorBeam(obj.transform); }
            catch(Exception error) { Debug.LogWarning("[ParksMovie] Projector beam unavailable: "+error.GetType().Name); }
          }
          var pose=(SimTransform)queryTransforms.Invoke(EntityManager,new object[]{e});
          obj.transform.SetPositionAndRotation(new Vector3(pose.m_Position.x,pose.m_Position.y,pose.m_Position.z),
            new Quaternion(pose.m_Rotation.value.x,pose.m_Rotation.value.y,pose.m_Rotation.value.z,pose.m_Rotation.value.w));
          current.Add(e);
        }
      }
      expired.Clear();
      foreach(var pair in panels) if(!current.Contains(pair.Key)) { UnityEngine.Object.Destroy(pair.Value); expired.Add(pair.Key); }
      foreach(var e in expired) panels.Remove(e);
      if(panels.Count>0 && speakerPositions.Count!=lastSpeakerCount) {
        lastSpeakerCount=speakerPositions.Count;
        Debug.Log("[ParksMovie] Detected "+lastSpeakerCount+" drive-in speaker props");
      }
    }

    sealed class Face {
      public float area,z,minX=float.PositiveInfinity,maxX=float.NegativeInfinity,minY=float.PositiveInfinity,maxY=float.NegativeInfinity;
      public void Include(Vector3 v) {
        minX=Mathf.Min(minX,v.x);maxX=Mathf.Max(maxX,v.x);
        minY=Mathf.Min(minY,v.y);maxY=Mathf.Max(maxY,v.y);
      }
    }

    bool Prepare(StaticObjectPrefab asset) {
      if(asset.m_Meshes==null||asset.m_Meshes.Length==0) return false;
      var render=asset.m_Meshes[0].m_Mesh as RenderPrefab; if(render==null) return false;
      Face best=null;
      try {
        var meshes=render.ObtainMeshes();
        var faces=new Dictionary<int,Face>();
        foreach(var mesh in meshes) {
          if(mesh==null) continue;
          var vertices=mesh.vertices;
          var indices=mesh.triangles;
          for(int i=0;i+2<indices.Length;i+=3) {
            var a=vertices[indices[i]];var b=vertices[indices[i+1]];var c=vertices[indices[i+2]];
            var cross=Vector3.Cross(b-a,c-a);
            if(cross.z<=0.1f || Mathf.Abs(a.z-b.z)>.025f || Mathf.Abs(a.z-c.z)>.025f) continue;
            int bucket=Mathf.RoundToInt(a.z*50); Face face;
            if(!faces.TryGetValue(bucket,out face)) { face=new Face();face.z=a.z;faces.Add(bucket,face); }
            face.area+=cross.z*.5f;face.Include(a);face.Include(b);face.Include(c);
          }
        }
        foreach(var f in faces.Values) {
          float w=f.maxX-f.minX,h=f.maxY-f.minY;
          if(w<24||h<8||w/h<1.35f||w/h>3.5f||f.area<w*h*.72f||f.minY<2f) continue;
          if(best==null||f.area>best.area) best=f;
        }
      } catch(Exception e) { Debug.LogWarning("[ParksMovie] Screen geometry: "+e.GetType().Name); }
      finally { render.ReleaseMeshes(); }
      if(best==null) { Debug.LogWarning("[ParksMovie] Projection face could not be located"); return false; }
      var shader=Shader.Find("HDRP/Unlit")??Shader.Find("Unlit/Texture");
      if(shader==null) return false;
      float x0=best.minX+.17f,x1=best.maxX-.17f,y0=best.minY+.17f,y1=best.maxY-.17f,z=best.z+.035f;
      screenMinimum=new Vector3(x0,y0,z);
      screenMaximum=new Vector3(x1,y1,z);
      panel=new Mesh();panel.name="Parks movie overlay";
      // Viewed from +Z, so U runs from local +X (viewer left) to local -X.
      panel.vertices=new[]{new Vector3(x1,y0,z),new Vector3(x0,y0,z),new Vector3(x0,y1,z),new Vector3(x1,y1,z)};
      panel.uv=new[]{new Vector2(0,0),new Vector2(1,0),new Vector2(1,1),new Vector2(0,1)};
      panel.triangles=new[]{0,2,1,0,3,2};panel.RecalculateNormals();panel.RecalculateBounds();
      material=new Material(shader);material.name="Parks movie material";
      texture=new Texture2D(Width,Height,TextureFormat.RGBA32,false);
      texture.wrapMode=TextureWrapMode.Clamp;texture.filterMode=FilterMode.Bilinear;
      DrawFilm(0); SetImage(texture);
      string film=Mod.ResolveMovie();
      if(File.Exists(film)) {
        try { Debug.Log("[ParksMovie] Playing Movie.mp4"); StartVideo(film); }
        catch(Exception error) {
          videoReady=false;
          SetImage(texture);
          Debug.LogWarning("[ParksMovie] Using built-in loop: "+error.GetType().Name);
        }
      }
      Debug.Log("[ParksMovie] Projection face "+(x1-x0)+" x "+(y1-y0)+" m");
      return true;
    }

    void AttachProjectorBeam(Transform screen) {
      Vector3 lens=new Vector3(-0.099f,5.17f,113.75f);
      Vector3 center=(screenMinimum+screenMaximum)*0.5f;
      Vector3 direction=center-lens;
      if(beamMaterial==null) CreateBeamAppearance(direction.magnitude-1.2f);
      var pivot=new GameObject("Parks Drive-In projector axis");
      pivot.transform.SetParent(screen,false);
      pivot.transform.localPosition=lens+0.65f*direction.normalized;
      pivot.transform.localRotation=Quaternion.LookRotation(direction,Vector3.up);
      var beam=new GameObject("Parks Drive-In visible beam");
      beam.transform.SetParent(pivot.transform,false);
      beam.AddComponent<MeshFilter>().sharedMesh=beamMesh;
      var renderer=beam.AddComponent<MeshRenderer>();
      renderer.sharedMaterial=beamMaterial;
      renderer.shadowCastingMode=ShadowCastingMode.Off;
      renderer.receiveShadows=false;
      renderer.enabled=false;
      beamRenderers.Add(renderer);
      Debug.Log("[ParksMovie] Additive projector beam attached");
    }

    void CreateBeamAppearance(float length) {
      var shader=Shader.Find("HDRP/Unlit");
      if(shader==null) throw new InvalidOperationException("HDRP unlit shader unavailable");
      var material=new Material(shader);
      material.name="Parks Drive-In additive beam";
      material.SetFloat("_SurfaceType",1f);
      material.SetFloat("_BlendMode",1f);
      material.SetFloat("_TransparentZWrite",0f);
      material.SetFloat("_AlphaCutoffEnable",0f);
      material.SetFloat("_DoubleSidedEnable",1f);
      material.SetFloat("_TransparentCullMode",0f);
      if(material.HasProperty("_EnableFogOnTransparent")) material.SetFloat("_EnableFogOnTransparent",0f);
      if(!HDMaterial.ValidateMaterial(material) || !material.HasProperty("_DstBlend")
          || material.GetFloat("_DstBlend")!=(float)BlendMode.One) {
        UnityEngine.Object.Destroy(material);
        throw new InvalidOperationException("Additive beam blending unavailable");
      }
      material.SetFloat("_CullMode",0f);
      if(material.HasProperty("_CullModeForward")) material.SetFloat("_CullModeForward",0f);
      material.renderQueue=(int)RenderQueue.Transparent;
      try {
        const int width=256,height=512;
        beamTexture=new Texture2D(width,height,TextureFormat.RGBA32,true,true);
        beamTexture.wrapMode=TextureWrapMode.Clamp;
        beamTexture.filterMode=FilterMode.Trilinear;
        var pixels=new Color32[width*height];
        var crossSection=new float[width];
        for(int x=0;x<width;x++) {
          float side=Mathf.Abs(2f*x/(width-1)-1f);
          // Fade to black before the mesh boundary so texture filtering cannot reveal its silhouette.
          float feather=1f-Mathf.SmoothStep(0f,1f,(side-0.36f)/0.53f);
          crossSection[x]=Mathf.Exp(-4.4f*side*side)*feather;
        }
        for(int y=0;y<height;y++) {
          float along=(float)y/(height-1);
          float fade=Mathf.SmoothStep(0f,1f,along/0.045f)*Mathf.Exp(-2.45f*along)
            *(1f-Mathf.SmoothStep(0f,1f,(along-0.56f)/0.41f));
          for(int x=0;x<width;x++) {
            byte value=(byte)Mathf.RoundToInt(98f*crossSection[x]*fade);
            pixels[y*width+x]=new Color32(value,value,value,255);
          }
        }
        beamTexture.SetPixels32(pixels);
        beamTexture.Apply(true,true);
        material.SetTexture("_UnlitColorMap",beamTexture);
        material.SetColor("_UnlitColor",new Color(0.70f,0.74f,0.80f,1f));
        float endHalfWidth=Mathf.Min(13.75f,0.3625f*(screenMaximum.x-screenMinimum.x));
        beamMesh=CreateBeamMesh(length,endHalfWidth);
        beamMaterial=material;
      } catch {
        UnityEngine.Object.Destroy(material);
        UnityEngine.Object.Destroy(beamTexture);
        UnityEngine.Object.Destroy(beamMesh);
        throw;
      }
    }

    static Mesh CreateBeamMesh(float length,float endHalfWidth) {
      const int segments=64;
      const float startHalfWidth=0.375f;
      endHalfWidth=Mathf.Max(endHalfWidth,startHalfWidth);
      float widthRatio=endHalfWidth/startHalfWidth;
      var vertices=new Vector3[3*(segments+1)];
      var uv=new Vector2[vertices.Length];
      var triangles=new int[12*segments];
      for(int row=0;row<=segments;row++) {
        float progress=(float)row/segments;
        // Use shorter strips near the lens, where the width changes most relative to itself.
        float halfWidth=startHalfWidth*Mathf.Pow(widthRatio,progress);
        float along=widthRatio>1.001f ? (halfWidth-startHalfWidth)/(endHalfWidth-startHalfWidth) : progress;
        int left=3*row;
        float distance=along*length;
        vertices[left]=new Vector3(-halfWidth,0f,distance);
        vertices[left+1]=new Vector3(0f,0f,distance);
        vertices[left+2]=new Vector3(halfWidth,0f,distance);
        uv[left]=new Vector2(0f,along);
        uv[left+1]=new Vector2(0.5f,along);
        uv[left+2]=new Vector2(1f,along);
        if(row==segments) break;
        // Split across the center so the brightest line stays on the lens-to-screen axis.
        int index=12*row;
        for(int column=0;column<2;column++) {
          int near=left+column;
          int far=near+3;
          triangles[index++]=near;
          triangles[index++]=far+1;
          triangles[index++]=near+1;
          triangles[index++]=near;
          triangles[index++]=far;
          triangles[index++]=far+1;
        }
      }
      var mesh=new Mesh();
      mesh.name="Parks Drive-In feathered beam";
      mesh.vertices=vertices;
      mesh.uv=uv;
      mesh.triangles=triangles;
      mesh.RecalculateNormals();
      mesh.RecalculateBounds();
      return mesh;
    }

    void OrientProjectorBeams() {
      if(beamMaterial==null) return;
      var camera=Camera.main;
      for(int i=beamRenderers.Count-1;i>=0;i--) {
        var renderer=beamRenderers[i];
        if(renderer==null) { beamRenderers.RemoveAt(i); continue; }
        renderer.enabled=videoReady;
        if(camera==null || !videoReady) continue;
        var anchor=renderer.transform.parent;
        Vector3 localCamera=anchor.InverseTransformPoint(camera.transform.position);
        if(localCamera.x*localCamera.x+localCamera.y*localCamera.y<0.04f) continue;
        float roll=Mathf.Atan2(-localCamera.x,localCamera.y)*Mathf.Rad2Deg;
        renderer.transform.localRotation=Quaternion.AngleAxis(roll,Vector3.forward);
      }
    }

    void UpdateProjectionLight(float now) {
      // Read just 144 pixels from a downscaled copy, asynchronously at four samples per second.
      if(now>=nextProjectionSample && !projectionReadPending && !projectionSamplingFailed
         && SystemInfo.supportsAsyncGPUReadback && videoTexture!=null) {
        nextProjectionSample=now+0.25f;
        if(projectionSample==null) {
          projectionSample=new RenderTexture(16,9,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
        }
        try {
          Graphics.Blit(videoTexture,projectionSample);
          projectionReadPending=true;
          AsyncGPUReadback.Request(projectionSample,0,TextureFormat.RGBA32,ReadProjectionSample);
        } catch(Exception error) {
          projectionReadPending=false;
          projectionSamplingFailed=true;
          Debug.LogWarning("[ParksMovie] Dynamic light sampling unavailable: "+error.GetType().Name);
        }
      }
      if(now<nextLightUpdate) return;
      nextLightUpdate=now+0.067f;
      if(beamMaterial!=null) {
        float strength=Mathf.Clamp(sceneBrightness,0.20f,1.10f)*0.92f;
        var tint=new Color(sceneColor.r*strength,sceneColor.g*strength,sceneColor.b*strength,1f);
        beamMaterial.SetColor("_UnlitColor",Color.Lerp(beamMaterial.GetColor("_UnlitColor"),tint,0.30f));
      }
    }

    void ReadProjectionSample(AsyncGPUReadbackRequest sample) {
      projectionReadPending=false;
      if(screenDestroyed) {
        UnityEngine.Object.Destroy(projectionSample);
        return;
      }
      if(sample.hasError) {
        projectionSamplingFailed=true;
        Debug.LogWarning("[ParksMovie] Video readback unavailable; using a fixed beam color");
        return;
      }
      var colors=sample.GetData<Color32>();
      Vector3 sum=Vector3.zero;
      for(int i=0;i<colors.Length;i++) {
        Color32 color=colors[i];
        sum+=new Vector3(color.r,color.g,color.b);
      }
      if(colors.Length==0) return;
      Vector3 average=sum/(255f*colors.Length);
      float brightness=Vector3.Dot(average,new Vector3(0.2126f,0.7152f,0.0722f));
      float peak=Mathf.Max(0.04f,Mathf.Max(average.x,Mathf.Max(average.y,average.z)));
      sceneColor=Color.Lerp(new Color(0.89f,0.93f,1f),
        new Color(average.x/peak,average.y/peak,average.z/peak),0.42f);
      sceneBrightness=Mathf.Lerp(0.20f,1.35f,Mathf.Sqrt(Mathf.Clamp01(brightness)));
    }

    void SetImage(Texture image) {
      if(material.HasProperty("_UnlitColorMap")) material.SetTexture("_UnlitColorMap",image);
      if(material.HasProperty("_MainTex")) material.SetTexture("_MainTex",image);
      if(material.HasProperty("_UnlitColor")) material.SetColor("_UnlitColor",Color.white);
      if(!material.HasProperty("_EmissiveColorMap") || !material.HasProperty("_EmissiveColor")) return;

      material.SetTexture("_EmissiveColorMap",image);
      if(material.HasProperty("_UseEmissiveIntensity")) material.SetFloat("_UseEmissiveIntensity",0f);
      HDMaterial.ValidateMaterial(material);
      material.EnableKeyword("_EMISSIVE_COLOR_MAP");
      material.SetColor("_UnlitColor",new Color(0.72f,0.72f,0.72f,1f));
      material.SetColor("_EmissiveColor",new Color(1.45f,1.42f,1.37f,1f));
    }

    void PositionScreenAudio() {
      if(panels.Count==0 || speakerPositions.Count==0) {
        screenAudio.mute=true;
        return;
      }
      var camera=Camera.main;
      Vector3 listener=camera!=null?camera.transform.position:playerObject.transform.position;
      Vector3 nearest=Vector3.zero;
      float bestDistance=float.PositiveInfinity;
      const float maxDistanceToScreen=190f;
      foreach(Vector3 speaker in speakerPositions) {
        float distance=(speaker-listener).sqrMagnitude;
        if(distance>=bestDistance) continue;
        foreach(GameObject screen in panels.Values) {
          if(screen==null) continue;
          Vector3 offset=speaker-screen.transform.position;
          if(offset.x*offset.x+offset.z*offset.z>maxDistanceToScreen*maxDistanceToScreen) continue;
          nearest=speaker;
          bestDistance=distance;
          break;
        }
      }
      if(!float.IsPositiveInfinity(bestDistance)) {
        playerObject.transform.position=nearest;
        screenAudio.mute=false;
      } else {
        screenAudio.mute=true;
      }
    }

    void StartVideo(string file) {
      videoTexture=new RenderTexture(1280,720,0,RenderTextureFormat.ARGB32);
      playerObject=new GameObject("Parks Drive-In video");
      screenAudio=playerObject.AddComponent<AudioSource>();
      screenAudio.playOnAwake=false;
      screenAudio.spatialBlend=1f;
      screenAudio.rolloffMode=AudioRolloffMode.Linear;
      screenAudio.minDistance=45f;
      screenAudio.maxDistance=240f;
      screenAudio.dopplerLevel=0f;
      screenAudio.volume=0.72f;
      screenAudio.mute=true;
      var v=playerObject.AddComponent<VideoPlayer>();
      v.playOnAwake=false;v.source=VideoSource.Url;v.url=new Uri(file).AbsoluteUri;
      v.renderMode=VideoRenderMode.RenderTexture;v.targetTexture=videoTexture;v.audioOutputMode=VideoAudioOutputMode.AudioSource;v.isLooping=true;
      v.controlledAudioTrackCount=1;
      v.EnableAudioTrack(0,true);
      v.SetTargetAudioSource(0,screenAudio);
      v.prepareCompleted+=p=>{
        SetImage(videoTexture);
        videoReady=true;
        PositionScreenAudio();
        Debug.Log("[ParksMovie] Prepared movie with "+p.audioTrackCount+" audio track(s)");
        p.Play();
      };
      v.errorReceived+=(p,message)=>{videoReady=false;SetImage(texture);Debug.LogWarning("[ParksMovie] Video playback failed; using built-in loop.");};
      v.Prepare();
    }

    void DrawFilm(float time) {
      int cut=(int)(time/5f)%3;
      float t=time%5f;
      for(int x=0;x<Width;x++) {
        float p=x/(float)Width,scroll=p+t*(cut==1?.11f:.038f);
        float ridge=.40f+.085f*Mathf.Sin(scroll*13+cut)+.038f*Mathf.Sin(scroll*28+2);
        float near=.235f+.065f*Mathf.Sin(scroll*11+1)+.027f*Mathf.Cos(scroll*31);
        float sunX=cut==1?.68f:.30f;
        for(int y=0;y<Height;y++) {
          float h=y/(float)Height,dx=p-sunX,dy=h-.69f;
          float r,g,b;
          if(h>.89f||h<.10f){r=8;g=8;b=10;}
          else if(h<near){r=21+18*h;g=21+13*h;b=31+20*h;}
          else if(h<ridge){r=45+40*h;g=35+16*h;b=58+30*h;}
          else if(dx*dx*3.16f+dy*dy<.009f){r=255;g=209;b=135;}
          else {r=242-112*h;g=117-32*h;b=78+44*h;}
          float road=(p-.49f)/(Mathf.Max(.02f,.33f-h));
          if(cut!=2 && h<.333f && h>.10f && Mathf.Abs(road)<.94f) {
            r=38;g=33;b=44;
            if(Mathf.Abs(road)<.028f&&Mathf.Repeat(.033f/(.345f-h)+t*2.5f,1)>.49f){r=185;g=124;b=72;}
          }
          float carX=cut==1?.30f+t*.07f:.54f-.035f*t;
          float carY=cut==1?.29f:.18f+.019f*t;
          float cx=p-carX,cy=h-carY;
          if(cut!=2 && (Mathf.Abs(cx)<.043f&&cy>-.008f&&cy<.025f||Mathf.Abs(cx+.006f)<.025f&&cy>=.025f&&cy<.047f)){r=24;g=23;b=32;}
          if(cut!=2&&Mathf.Abs(Mathf.Abs(cx)-.031f)<.007f&&cy>.002f&&cy<.013f){r=252;g=84;b=38;}
          int grain=((x*17+y*29+(int)(time*20)*13)^(x*y*7))%11-5;
          float fade=Mathf.Clamp01(Mathf.Min(t,5-t)*5f);
          pixels[y*Width+x]=new Color32((byte)((r+grain)*fade),(byte)((g+grain)*fade),(byte)((b+grain)*fade),255);
        }
      }
      texture.SetPixels32(pixels);texture.Apply(false,false);
    }

    protected override void OnDestroy() {
      screenDestroyed=true;
      if(!projectionReadPending) UnityEngine.Object.Destroy(projectionSample);
      beamRenderers.Clear();
      UnityEngine.Object.Destroy(beamMesh);
      UnityEngine.Object.Destroy(beamTexture);
      UnityEngine.Object.Destroy(beamMaterial);
      foreach(var o in panels.Values) UnityEngine.Object.Destroy(o);
      UnityEngine.Object.Destroy(playerObject);UnityEngine.Object.Destroy(panel);
      UnityEngine.Object.Destroy(material);UnityEngine.Object.Destroy(texture);
      UnityEngine.Object.Destroy(videoTexture);
      base.OnDestroy();
    }
  }
  public sealed class FenceFinishSystem : GameSystemBase {
    EntityQuery fences;
    PrefabSystem prefabs;
    MethodInfo getRef, getColor, setColor;
    float nextScan;
    bool failed;
    Entity fencePrefab=Entity.Null;
    static readonly UnityEngine.Color siding = new Color32(118, 82, 63, 255);
    static readonly ComponentType colorType = ComponentType.ReadWrite<Game.Net.NetCustomColorVariation>();
    static readonly ComponentType updated = ComponentType.ReadWrite<Game.Common.Updated>();
    protected override void OnCreate() {
      base.OnCreate();
      fences=GetEntityQuery(ComponentType.ReadOnly<Game.Net.Edge>(),ComponentType.ReadOnly<Game.Common.Owner>(),
        ComponentType.ReadOnly<PrefabRef>(),ComponentType.Exclude<Game.Tools.Temp>(),ComponentType.Exclude<Game.Common.Deleted>());
      prefabs=World.GetOrCreateSystemManaged<PrefabSystem>();
      foreach(var m in typeof(EntityManager).GetMethods()) {
        var p=m.GetParameters();
        if (!m.IsGenericMethodDefinition || p.Length==0 || p[0].ParameterType!=typeof(Entity)) continue;
        if (m.Name=="GetComponentData" && p.Length==1) {
          getRef=m.MakeGenericMethod(typeof(PrefabRef));
          getColor=m.MakeGenericMethod(typeof(Game.Net.NetCustomColorVariation));
        }
        if(m.Name=="SetComponentData" && p.Length==2)
          setColor=m.MakeGenericMethod(typeof(Game.Net.NetCustomColorVariation));
      }
    }
    protected override void OnUpdate() {
      if(failed || Time.realtimeSinceStartup<nextScan) return;
      nextScan=Time.realtimeSinceStartup+3;
      try { ApplyFinish(); }
      catch(Exception e) { failed=true; Debug.LogWarning("[ParksMovie] Fence finish disabled: "+e.GetType().Name); }
    }
    void ApplyFinish() {
      if(fencePrefab!=Entity.Null && !EntityManager.Exists(fencePrefab)) fencePrefab=Entity.Null;
      var ownerReader=GetArray<Game.Common.Owner>();
      var prefabReader=GetArray<PrefabRef>();
      var alloc=new object[]{(AllocatorManager.AllocatorHandle)Allocator.Temp};
      var pending=new List<Entity>();
      using(var entities=fences.ToEntityArray(Allocator.Temp))
      using(var owners=(NativeArray<Game.Common.Owner>)ownerReader.Invoke(fences,alloc))
      using(var refs=(NativeArray<PrefabRef>)prefabReader.Invoke(fences,alloc)) {
        Entity last=Entity.Null; bool matchingFence=false;
        var seen=new Dictionary<Entity,bool>();
        for(int i=0;i<entities.Length;i++) {
          if(last!=refs[i].m_Prefab) {
            last=refs[i].m_Prefab;matchingFence=(fencePrefab!=Entity.Null && fencePrefab==last) || (fencePrefab==Entity.Null && prefabs.GetPrefabName(last)=="NA_FenceResidentialHigh04");
            if(matchingFence) fencePrefab=last;
          }
          if(!matchingFence) continue;
          Entity owner=owners[i].m_Owner; bool isParks;
          if(!seen.TryGetValue(owner,out isParks)) {
            isParks=EntityManager.Exists(owner)&&EntityManager.HasComponent(owner,ComponentType.ReadOnly<PrefabRef>())&&
              string.Equals(prefabs.GetPrefabName(((PrefabRef)getRef.Invoke(EntityManager,new object[]{owner})).m_Prefab),
                "Parks Drive-IN",StringComparison.OrdinalIgnoreCase);
            seen.Add(owner,isParks);
          }
          if(isParks) pending.Add(entities[i]);
        }
      }
      var finish=new Game.Net.NetCustomColorVariation{m_ColorSet=new Game.Rendering.ColorSet{
        m_Channel0=siding,m_Channel1=siding,m_Channel2=siding}};
      foreach(var entity in pending) {
        if(EntityManager.HasComponent(entity,colorType)) {
          var old=(Game.Net.NetCustomColorVariation)getColor.Invoke(EntityManager,new object[]{entity});
          if(old.m_ColorSet.m_Channel0==siding&&old.m_ColorSet.m_Channel1==siding&&old.m_ColorSet.m_Channel2==siding) continue;
        } else EntityManager.AddComponent(entity,colorType);
        setColor.Invoke(EntityManager,new object[]{entity,finish});
        if(!EntityManager.HasComponent(entity,updated)) EntityManager.AddComponent(entity,updated);
      }
    }
    static MethodInfo GetArray<T>() {
      foreach(var m in typeof(EntityQuery).GetMethods())
        if(m.Name=="ToComponentDataArray"&&m.GetParameters().Length==1) return m.MakeGenericMethod(typeof(T));
      throw new MissingMethodException("EntityQuery.ToComponentDataArray");
    }
  }
}



















