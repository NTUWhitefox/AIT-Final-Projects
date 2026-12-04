using System;
using System.Collections.Generic;
using AIT.Riding.Authoring;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AIT.Riding.Editor
{
    internal sealed class DistrictSurfacePreview
    {
        readonly List<Object> assets = new();
        GameObject root;

        internal bool Visible => root;
        internal string Error { get; private set; }

        internal void Update(DistrictGeometry geometry)
        {
            Clear();
            Error = null;
            if (geometry == null || geometry.roads.Count == 0 || geometry.issues.Count != 0) return;
            try
            {
                var layers = DistrictPavement.Build(geometry);
                var shader = Shader.Find("Universal Render Pipeline/Lit");
                if (!shader) throw new InvalidOperationException("找不到道路預覽使用的材質。");
                root = new GameObject("District surface preview") { hideFlags = HideFlags.HideAndDontSave };
                foreach (var layer in layers)
                {
                    var obj = new GameObject(layer.name, typeof(MeshFilter), typeof(MeshRenderer))
                        { hideFlags = HideFlags.HideAndDontSave };
                    obj.transform.SetParent(root.transform, false);
                    var mesh = layer.surface.Mesh(layer.name);
                    mesh.hideFlags = HideFlags.HideAndDontSave;
                    assets.Add(mesh);
                    var material = layer.CreateMaterial(shader);
                    material.hideFlags = HideFlags.HideAndDontSave;
                    assets.Add(material);
                    obj.GetComponent<MeshFilter>().sharedMesh = mesh;
                    obj.GetComponent<MeshRenderer>().sharedMaterial = material;
                }
            }
            catch (Exception error)
            {
                Clear();
                Error = error.Message;
            }
        }

        internal void Clear()
        {
            if (root) Object.DestroyImmediate(root);
            root = null;
            foreach (var asset in assets) Object.DestroyImmediate(asset);
            assets.Clear();
        }
    }
}
