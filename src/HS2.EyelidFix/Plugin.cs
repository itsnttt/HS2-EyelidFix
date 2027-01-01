using System;
using System.Collections.Generic;
using AIChara;
using HarmonyLib;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BepInEx;
using UnityEngine;

[BepInPlugin("local.hs2.eyelidfix","HS2 Eyelid Fix","1.0.1")]
public sealed class EyelidFix : BaseUnityPlugin
{
    Harmony hooks;
    void Awake()
    {
        hooks = new Harmony("local.hs2.eyelidfix");
        hooks.Patch(AccessTools.Method(typeof(ChaControl), "SetFaceBaseMaterial"),
            postfix: new HarmonyMethod(typeof(EyelidFix), "HeadReady"));
        foreach (var face in FindObjectsOfType<CmpFace>()) AttachFace(face);
    }
    static void HeadReady(ChaControl __instance) { AttachFace(__instance.cmpFace); }
    static void AttachFace(CmpFace face)
    {
        if (!face || face.targetCustom == null) return;
        Attach(face.targetCustom.rendHead);
        Attach(face.targetCustom.rendEyelashes);
    }
    void OnDestroy() { if (hooks != null) hooks.UnpatchSelf(); }
    static void Attach(Renderer renderer) {
            var r = renderer as SkinnedMeshRenderer;
            if(r && !r.GetComponent<EyelidUV>()) r.gameObject.AddComponent<EyelidUV>();
    }
}

[DefaultExecutionOrder(31000)]
public sealed class EyelidUV : MonoBehaviour
{
    SkinnedMeshRenderer head;
    Mesh source, instance;
    Vector2[] rest, frame;
    static readonly string[] names = {
        "e01_close", "e02_close_R", "e03_close_L", "e04_warai", "e04_warai_cl",
        "e05_damage", "e06_damage_R", "e07_damage_L", "e09_wink_R", "e10_wink_L",
        "e11_wink_cl", "e12_wink_half", "e14_ikari_cl"
    };
    readonly int[] shape = new int[names.Length];
    readonly Vector2[][] offset = new Vector2[names.Length][];
    readonly float[] weights = new float[names.Length];
    sealed class Solutions
    {
        public Vector3[] closing;
        public readonly Dictionary<int, Task<Vector2[]>> jobs = new Dictionary<int, Task<Vector2[]>>();
    }
    static readonly ConditionalWeakTable<Mesh, Solutions> cache = new ConditionalWeakTable<Mesh, Solutions>();
    Solutions solutions;
    readonly int[][] affected = new int[names.Length][];
    readonly float[] readyAt = new float[names.Length];
    readonly float[] applied = new float[names.Length];
    float[] totals;
    Vector3[] vertices;
    int[] triangles;
    bool reportedApplication;
    void Awake() { head=GetComponent<SkinnedMeshRenderer>(); }
    void Bind(Mesh mesh)
    {
        source=mesh;
        if(!mesh || !mesh.isReadable) return;
        bool lash = mesh.GetBlendShapeIndex("lash.e05_damage") >= 0;
        string prefix = lash ? "lash." : "head.";
        solutions=cache.GetValue(mesh, ignored => new Solutions());
        rest=mesh.uv;
        vertices=mesh.vertices;
        if(rest.Length!=vertices.Length) return;
        triangles=mesh.triangles;
        for(int s=0;s<names.Length;s++) {
            shape[s]=mesh.GetBlendShapeIndex(prefix+names[s]);
            offset[s]=null; weights[s]=0; applied[s]=0; affected[s]=null;
        }
        frame=new Vector2[rest.Length]; totals=new float[rest.Length];
        instance=Instantiate(mesh);
        instance.name=mesh.name;
        Swap(instance);
        reportedApplication=false;
    }
    void Swap(Mesh next)
    {
        var weights=new float[next.blendShapeCount];
        for(int i=0;i<weights.Length;i++) weights[i]=head.GetBlendShapeWeight(i);
        head.sharedMesh=next;
        for(int i=0;i<weights.Length;i++) head.SetBlendShapeWeight(i,weights[i]);
    }
    static float Cross(Vector2 a, Vector2 b) { return a.x*b.y-a.y*b.x; }
    Task<Vector2[]> Solution(int slot)
    {
        int index = shape[slot];
        Task<Vector2[]> job;
        if (solutions.jobs.TryGetValue(index, out job)) return job;
        // Snapshot Unity data on the main thread. The worker only sees arrays.
        var delta = new Vector3[vertices.Length];
        int key = source.GetBlendShapeFrameCount(index) - 1;
        if (key >= 0) source.GetBlendShapeFrameVertices(index, key, delta, null, null);
        var pos = vertices;
        var uv = rest;
        var tri = triangles;
        bool close = names[slot].Contains("_close");
        if (solutions.closing == null) solutions.closing = ClosingDelta();
        var closing = solutions.closing;
        job = Task.Run(() => Solve(pos, uv, tri, delta, close, closing));
        solutions.jobs.Add(index, job);
        return job;
    }
    // Full closure of both eyes, used to recognise split-crease heads. Empty for eyelashes.
    Vector3[] ClosingDelta()
    {
        int index = source.GetBlendShapeIndex("head.e01_close");
        int key = index < 0 ? -1 : source.GetBlendShapeFrameCount(index) - 1;
        if (key < 0) return new Vector3[0];
        var delta = new Vector3[vertices.Length];
        source.GetBlendShapeFrameVertices(index, key, delta, null, null);
        return delta;
    }
    static bool[] Borders(int n, int[] tri)
    {
        var edgeCounts=new Dictionary<long,int>();
        var border=new bool[n];
        for(int k=0;k<tri.Length;k++) {
            int a=tri[k], b=tri[k-k%3+(k%3+1)%3];
            long id=((long)Math.Min(a,b)<<32)|(uint)Math.Max(a,b);
            int count; edgeCounts.TryGetValue(id,out count); edgeCounts[id]=count+1;
        }
        foreach(var pair in edgeCounts) if(pair.Value!=2) {
            border[(int)(pair.Key>>32)]=true; border[(int)(pair.Key & 0xffffffffL)]=true;
        }
        return border;
    }
    // Give stretched triangles room to borrow texture area from the
    // adjacent lid surface while keeping the rest of the face fixed.
    static bool[] Region(int n, int[] tri, Vector3[] delta, bool ordinaryClose)
    {
        var region = new bool[n];

        for (int v = 0; v < n; v++)
            region[v] = ordinaryClose ? delta[v].y < -.0001f : delta[v].sqrMagnitude > 1e-8f;
        for (int ring = 0; ring < 3; ring++) {
            var expanded = (bool[])region.Clone();
            for (int k = 0; k < tri.Length; k++) {
                if (!region[tri[k]]) continue;
                int start = k - k % 3;
                for (int j = 0; j < 3; j++) expanded[tri[start+j]] = true;
            }
            region = expanded;
        }
        return region;
    }
    // Vertices duplicated only for hard shading share a position, movement and
    // (almost) a UV. Returns the first vertex of each such group.
    static int[] Weld(Vector3[] pos, Vector2[] uv, Vector3[] delta)
    {
        var groups=new Dictionary<Vector3,List<int>>();
        var first=new int[pos.Length];
        for(int v=0;v<pos.Length;v++) {
            first[v]=v;
            List<int> group;
            if(!groups.TryGetValue(pos[v],out group)) groups[pos[v]]=group=new List<int>();
            foreach(int u in group) {
                var t=uv[v]-uv[u]; var d=delta[v]-delta[u];
                if(Mathf.Abs(t.x)>=2e-4f || Mathf.Abs(t.y)>=2e-4f || d.sqrMagnitude>=1e-10f) continue;
                first[v]=u;
                break;
            }
            if(first[v]==v) group.Add(v);
        }
        return first;
    }
    static int[] WeldTriangles(int[] tri, int[] first)
    {
        var welded=new List<int>(tri.Length);
        for(int k=0;k<tri.Length;k+=3) {
            int a=first[tri[k]], b=first[tri[k+1]], c=first[tri[k+2]];
            if(a==b || b==c || a==c) continue;
            welded.Add(a); welded.Add(b); welded.Add(c);
        }
        return welded.ToArray();
    }
    static List<int>[] Neighbours(int n, int[] tri)
    {
        var near=new List<int>[n];
        for(int k=0;k<tri.Length;k++) {
            if(near[tri[k]]==null) near[tri[k]]=new List<int>();
            near[tri[k]].Add(tri[k-k%3+(k%3+1)%3]);
            near[tri[k]].Add(tri[k-k%3+(k%3+2)%3]);
        }
        return near;
    }
    // Duplicated vertices inside the region that are not real borders.
    static bool[] Doubled(bool[] original, bool[] border, bool[] region, int[] first)
    {
        var doubled=new bool[first.Length];
        for(int v=0;v<first.Length;v++)
            if(original[v] && region[first[v]] && !border[first[v]]) doubled[first[v]]=true;
        return doubled;
    }
    // Walk outwards from the eye opening and pin the first duplicated row, the
    // lid margin, so makeup stays at the lashes. Rows behind it are the crease.
    // Inner marks the vertices between the opening and that row.
    static List<int> PinMargin(List<int>[] near, bool[] border, bool[] region, bool[] doubled, out bool[] inner)
    {
        var margin=new List<int>();
        var seen=inner=new bool[border.Length];
        var open=new Queue<int>();
        for(int v=0;v<border.Length;v++) if(border[v] && region[v]) { seen[v]=true; open.Enqueue(v); }
        while(open.Count>0) {
            int v=open.Dequeue();
            if(near[v]==null) continue;
            foreach(int u in near[v]) {
                if(seen[u] || border[u] || !region[u]) continue;
                seen[u]=true;
                if(doubled[u]) { border[u]=true; margin.Add(u); seen[u]=false; }
                else open.Enqueue(u);
            }
        }
        return margin;
    }
    // Head type 1 (and heads derived from it) has a hard-shaded crease above the
    // margin, exactly where the closing lid stretches most. Pinning part of that
    // crease as a border leaves a visible step in eyeshadow.
    static bool HasSplitCrease(Vector3[] pos, Vector2[] uv, int[] tri, Vector3[] closing, bool[] original)
    {
        var first=Weld(pos,uv,closing);
        tri=WeldTriangles(tri,first);
        var border=Borders(pos.Length,tri);
        var region=Region(pos.Length,tri,closing,true);
        var doubled=Doubled(original,border,region,first);
        var near=Neighbours(pos.Length,tri);
        bool[] inner;
        PinMargin(near,border,region,doubled,out inner);
        int stretched=0;
        for(int v=0;v<pos.Length;v++) {
            if(!doubled[v] || border[v]) continue;
            foreach(int u in near[v]) {
                var e=pos[v]-pos[u];
                if((e+closing[v]-closing[u]).sqrMagnitude<=9f*e.sqrMagnitude) continue;
                stretched++;
                break;
            }
        }
        return stretched>=6;
    }
    // The strip between margin and crease moves with the margin as one piece. It
    // is not stretched, so keep it still instead of letting the skin above drag it.
    static void PinRigidStrip(List<int>[] near, bool[] border, bool[] region, bool[] inner, Vector3[] delta, List<int> margin)
    {
        float most=0;
        foreach(var d in delta) most=Mathf.Max(most,d.magnitude);
        var need=new float[delta.Length];
        var open=new Queue<int>();
        foreach(int v in margin) if(delta[v].magnitude>most*.3f) { need[v]=delta[v].magnitude*.8f; open.Enqueue(v); }
        while(open.Count>0) {
            int v=open.Dequeue();
            foreach(int u in near[v]) {
                if(border[u] || inner[u] || !region[u] || delta[u].magnitude<need[v]) continue;
                border[u]=true; need[u]=need[v];
                open.Enqueue(u);
            }
        }
    }
    static Vector2[] Solve(Vector3[] pos, Vector2[] uv, int[] tri, Vector3[] delta, bool ordinaryClose, Vector3[] closing)
    {
        int n = uv.Length;
        var shifts = new Vector2[n];
        var border = Borders(n, tri);
        int[] first = null;
        if (closing.Length == n && HasSplitCrease(pos, uv, tri, closing, border)) {
            first = Weld(pos, uv, delta);
            tri = WeldTriangles(tri, first);
        }
        var region = Region(n, tri, delta, ordinaryClose);
        if (first != null) {
            var original = border;
            border = Borders(n, tri);
            var near = Neighbours(n, tri);
            bool[] inner;
            var margin = PinMargin(near, border, region, Doubled(original, border, region, first), out inner);
            PinRigidStrip(near, border, region, inner, delta, margin);
        }
        var links=new List<int>[n];
        for(int i=0;i<tri.Length;i++) {
            int v=tri[i];
            if(border[v] || !region[v]) continue;
            if(links[v]==null) links[v]=new List<int>();
            links[v].Add(i);
        }
        // Match UV edge lengths to deformed surface lengths. Pin open borders
        // and reject steps that would flip or collapse a texture triangle.
        for(int pass=0;pass<40;pass++) for(int v=0;v<n;v++) {
            if(links[v]==null) continue;
            var goal=Vector2.zero; float sum=0;
            foreach(int k in links[v]) {
                int t=k-k%3;
                for(int j=1;j<=2;j++) {
                    int b=tri[t+(k%3+j)%3];
                    var e=pos[v]-pos[b];
                    float len=e.magnitude;
                    if(len<1e-6f) continue;
                    float scale=Mathf.Clamp((e+delta[v]-delta[b]).magnitude/len,.4f,6f);
                    float w=1f/len;
                    goal+=w*(shifts[b]+(uv[v]-uv[b])*(scale-1));
                    sum+=w;
                }
            }
            if(sum==0) continue;
            var candidate=Vector2.Lerp(shifts[v],Vector2.ClampMagnitude(goal/sum,.018f),.65f);
            foreach(int k in links[v]) {
                int t=k-k%3,b=tri[t+(k%3+1)%3],c=tri[t+(k%3+2)%3];
                float old=Cross(uv[b]-uv[v],uv[c]-uv[v]);
                var point=uv[v]+candidate;
                if(Mathf.Abs(old)>1e-10f && Cross(uv[b]+shifts[b]-point,uv[c]+shifts[c]-point)/old<.35f) {
                    var from = uv[v] + shifts[v];
                    float currentArea = Cross(uv[b]+shifts[b]-from, uv[c]+shifts[c]-from)/old;
                    float proposedArea = Cross(uv[b]+shifts[b]-point, uv[c]+shifts[c]-point)/old;
                    float fraction = Mathf.Clamp01((currentArea-.36f)/(currentArea-proposedArea));
                    candidate = Vector2.Lerp(shifts[v], candidate, fraction);
                }
            }
            shifts[v]=candidate;
        }
        if(first!=null) for(int v=0;v<n;v++) shifts[v]=shifts[first[v]];
        return shifts;
    }
    void LateUpdate()
    {
        var mesh=head.sharedMesh;
        if(instance ? mesh!=instance : mesh!=source) {
            if(instance) Destroy(instance);
            instance=null;
            Bind(mesh);
        }
        if(!instance || head.sharedMesh!=instance) return;
        bool changed=false;
        float now=Time.realtimeSinceStartup;
        for(int s=0; s<shape.Length; s++) {
            float value=ReadWeight(s);

            weights[s]=value;
        }
        // Poll only active shapes whose solution has not arrived yet.
        for (int s=0;s<shape.Length;s++) {
            if (weights[s]==0 || offset[s]!=null) continue;
            var job=Solution(s);
            if (!job.IsCompleted) continue;
            if (job.IsFaulted) {
                Debug.LogException(job.Exception);
                offset[s]=new Vector2[rest.Length];
            } else offset[s]=job.Result;
            var indices=new List<int>();
            for(int v=0;v<rest.Length;v++) if(offset[s][v].sqrMagnitude>=1e-18f) indices.Add(v);
            affected[s]=indices.ToArray();
            readyAt[s]=now;
        }
        for(int s=0;s<shape.Length;s++) {
            float w=weights[s];
            if(s==1 || s==2) w=Mathf.Min(w,1-weights[0]);
            float next=offset[s]==null ? 0f : w*Mathf.Clamp01((now-readyAt[s])/.06f);
            changed |= applied[s]!=next;
            applied[s]=next;
        }
        if(!changed) return;
        // The paired close shapes share one budget per side. Independent
        // expressions only consume budget where their solved offsets overlap.

        Array.Clear(frame,0,frame.Length);
        Array.Clear(totals,0,totals.Length);
        for(int s=0;s<shape.Length;s++) {
            float w=applied[s];
            if(w==0) continue;
            foreach(int v in affected[s]) {
                frame[v]+=offset[s][v]*w;
                totals[v]+=w;
            }
        }
        for(int v=0;v<rest.Length;v++)
            frame[v]=totals[v]==0 ? rest[v] : rest[v]+frame[v]/Mathf.Max(1f,totals[v]);
        instance.uv=frame;
        if(!reportedApplication && Array.Exists(weights, w => w>.2f)) {
            int moved=0;
            for(int i=0;i<rest.Length;i++) if((frame[i]-rest[i]).sqrMagnitude>1e-12f) moved++;
            if (moved>0) Debug.Log("[HS2 Eyelid Fix] "+head.name+" moved UV vertices "+moved+"/"+rest.Length);
            reportedApplication=moved>0;
        }
    }
    float ReadWeight(int slot) { return shape[slot]<0 ? 0f : Mathf.Clamp01(head.GetBlendShapeWeight(shape[slot])*.01f); }
    void OnDestroy()
    {
        if(instance && head && head.sharedMesh==instance && source) Swap(source);
        if(instance) Destroy(instance);
    }
}
