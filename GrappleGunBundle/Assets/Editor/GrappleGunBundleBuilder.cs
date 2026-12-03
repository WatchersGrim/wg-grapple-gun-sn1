using UnityEngine;
using UnityEditor;
using System.IO;

public static class GrappleGunBundleBuilder
{
    const string BUNDLE = "grapplegun";
    const string MATERIAL = "Assets/GrappleGunWhite.mat";
    const string PREFAB = "Assets/GrappleGunModel";
    const string TEXTURE = "Assets/grapplegun_basecolor.jpg";

    static GameObject LoadModel()
    {
        var m = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/grapplegun");
        if (m != null) return m;
        var gos = AssetDatabase.FindAssets("t:GameObject");
        foreach (var guid in gos)
        {
            var p = AssetDatabase.GUIDToAssetPath(guid);
            if (p == "Assets/grapplegun") { m = AssetDatabase.LoadAssetAtPath<GameObject>(p); if (m != null) return m; }
        }
        return AssetDatabase.LoadAssetAtPath<GameObject>("Assets/grapplegun.obj");
    }

    [MenuItem("GrappleGun/Build AssetBundle")]
    public static void Build()
    {
        var model = LoadModel();
        if (model == null)
        {
            Debug.LogError("GrappleGunBundleBuilder: model not found. GameObjects in project:");
            foreach (var guid in AssetDatabase.FindAssets("t:GameObject"))
                Debug.Log("  " + AssetDatabase.GUIDToAssetPath(guid));
            return;
        }

        var shader = Shader.Find("Diffuse")
                     ?? Shader.Find("Legacy Shaders/Diffuse")
                     ?? Shader.Find("Standard");
        if (shader == null) { Debug.LogError("GrappleGunBundleBuilder: no suitable built-in shader found"); return; }

        var mat = new Material(shader) { color = Color.white };
        var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(TEXTURE);
        if (tex != null) mat.SetTexture("_MainTex", tex);
        else Debug.LogWarning("GrappleGunBundleBuilder: basecolor texture not found at " + TEXTURE);
        AssetDatabase.CreateAsset(mat, MATERIAL);

        var instance = (GameObject)UnityEngine.Object.Instantiate(model);
        int renderers = 0;
        foreach (var r in instance.GetComponentsInChildren<Renderer>(true)) { r.sharedMaterial = mat; renderers++; }
        PrefabUtility.CreatePrefab(PREFAB + ".prefab", instance);
        UnityEngine.Object.DestroyImmediate(instance);

        var build = new AssetBundleBuild[]
        {
            new AssetBundleBuild { assetBundleName = BUNDLE, assetNames = new string[] { PREFAB + ".prefab" } }
        };

        string outDir = "Bundles";
        if (!Directory.Exists(outDir)) Directory.CreateDirectory(outDir);

        bool ok = BuildPipeline.BuildAssetBundles(outDir, build, BuildAssetBundleOptions.None, BuildTarget.StandaloneWindows64);
        string outPath = Path.Combine(outDir, BUNDLE);
        long size = File.Exists(outPath) ? new FileInfo(outPath).Length : -1;
        Debug.Log("GrappleGunBundleBuilder: RESULT ok=" + ok + " renderers=" + renderers + " out=" + outPath + " size=" + size);
    }
}
