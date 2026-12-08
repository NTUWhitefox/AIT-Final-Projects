using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AIT.Riding.Editor
{
    internal static class DistrictVehiclePaint
    {
        internal const string ShaderName = "AIT/Parked Vehicle Paint";
        internal static bool IsPaint(Material material) => material && material.shader && material.shader.name == ShaderName;

        internal static void Apply(GameObject visual, DistrictVehicleAppearance appearance, Func<Material, Material> save = null)
        {
            if (!appearance.customColour && appearance.livery == DistrictVehicleLivery.Plain) return;
            var replacements = new Dictionary<Material, Material>();
            foreach (var renderer in visual.GetComponentsInChildren<MeshRenderer>())
            {
                var shared = renderer.sharedMaterials;
                if (!shared.Any(IsPaint)) continue;
                renderer.sharedMaterials = shared.Select(Replace).ToArray();
            }

            Material Replace(Material source)
            {
                if (!IsPaint(source)) return source;
                if (replacements.TryGetValue(source, out var known)) return known;
                var paint = new Material(source);
                var datum = source.GetVector("_BodyDatum");
                Color body = appearance.customColour ? (Color)appearance.colour : source.color;
                var accent = appearance.livery == DistrictVehicleLivery.Plain ? body :
                    appearance.accent.a == 0 ? (Color)DistrictVehicleAppearance.Default.accent : (Color)appearance.accent;
                paint.color = body;
                paint.SetColor("_Accent", accent);
                paint.SetFloat("_Livery", (int)appearance.livery);
                if (save == null) paint.hideFlags = HideFlags.HideAndDontSave;
                else
                {
                    string key = FormattableString.Invariant($"{body:R}|{accent:R}|{datum:R}|{appearance.livery}|{source.GetFloat("_Smoothness"):R}");
                    paint.name = "Vehicle paint " + Hash128.Compute(key);
                    paint = save(paint);
                }
                return replacements[source] = paint;
            }
        }

        internal static void DestroyPreviewPaint(GameObject visual)
        {
            foreach (var material in visual.GetComponentsInChildren<MeshRenderer>().SelectMany(renderer => renderer.sharedMaterials)
                .Where(material => IsPaint(material) && !EditorUtility.IsPersistent(material)).Distinct())
                Object.DestroyImmediate(material);
        }
    }
}
