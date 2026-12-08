using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;

namespace AIT.Riding.Editor
{
    internal static class DistrictFacadePaint
    {
        const string ShaderName = "AIT/District Facade Paint";
        const string SurfacePath = "Assets/MotorSimulatorAssets/Materials/BuildingFinishes/";

        internal static void Apply(GameObject visual, Color32 colour, DistrictWallFinish finish, bool repaint, Color32 trim, float front,
            Func<Material, Material> save)
        {
            if (colour.a == 0 && finish == DistrictWallFinish.Painted && trim.a == 0) return;
            var shader = Shader.Find(ShaderName);
            if (!shader) return;
            var texture = finish switch
            {
                DistrictWallFinish.Aggregate => AssetDatabase.LoadAssetAtPath<Texture2D>(SurfacePath + "ExposedAggregate.png"),
                DistrictWallFinish.Tile => AssetDatabase.LoadAssetAtPath<Texture2D>(SurfacePath + "SmallWallTile.png"),
                _ => null
            };
            var replacements = new Dictionary<(Material, Vector4), Material>();
            foreach (var renderer in visual.GetComponentsInChildren<MeshRenderer>())
            {
                var materials = renderer.sharedMaterials;
                var frontPlane = trim.a == 0 ? Vector4.zero : (visual.transform.worldToLocalMatrix * renderer.localToWorldMatrix).GetRow(2);
                if (trim.a != 0) frontPlane.w -= front;
                bool changed = false;
                for (int i = 0; i < materials.Length; i++)
                {
                    var source = materials[i];
                    if (!source || !source.name.Equals("Kobo_palette32", StringComparison.Ordinal) || !source.mainTexture)
                        continue;
                    if (!replacements.TryGetValue((source, frontPlane), out var variant))
                    {
                        string identity = AssetDatabase.GetAssetPath(source.mainTexture) + ColorUtility.ToHtmlStringRGB(colour);
                        if (finish != DistrictWallFinish.Painted || trim.a != 0 || repaint)
                            identity += finish + ColorUtility.ToHtmlStringRGBA(trim) + repaint;
                        if (trim.a != 0) identity += FormattableString.Invariant($"{frontPlane.x:F4},{frontPlane.y:F4},{frontPlane.z:F4},{frontPlane.w:F4}");
                        variant = new Material(shader)
                        {
                            name = "Facade " + Hash128.Compute(identity),
                            color = colour.a == 0 ? Color.white : (Color)colour,
                            mainTexture = source.mainTexture,
                            mainTextureScale = source.mainTextureScale,
                            mainTextureOffset = source.mainTextureOffset
                        };
                        variant.SetColor("_ShopTrim", trim);
                        variant.SetVector("_FrontPlane", frontPlane);
                        variant.SetFloat("_Repaint", repaint && colour.a != 0 ? 1 : 0);
                        if (texture)
                        {
                            variant.SetTexture("_FinishMap", texture);
                            variant.SetFloat("_FinishScale", finish == DistrictWallFinish.Tile ? .83f : 1.22f);
                            variant.EnableKeyword("_FACADE_FINISH");
                        }
                        if (save == null) variant.hideFlags = HideFlags.HideAndDontSave;
                        else variant = save(variant);
                        replacements[(source, frontPlane)] = variant;
                    }
                    materials[i] = variant;
                    changed = true;
                }
                if (changed) renderer.sharedMaterials = materials;
            }
        }

        internal static void Cleanup(GameObject visual)
        {
            foreach (var item in visual.GetComponentsInChildren<MeshRenderer>().SelectMany(part => part.sharedMaterials)
                .Where(item => item && item.shader && item.shader.name == ShaderName && !EditorUtility.IsPersistent(item)).Distinct())
                UnityEngine.Object.DestroyImmediate(item);
        }
    }
}
