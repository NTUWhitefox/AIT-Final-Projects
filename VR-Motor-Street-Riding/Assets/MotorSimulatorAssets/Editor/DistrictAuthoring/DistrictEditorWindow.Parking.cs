using System;
using System.IO;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;

namespace AIT.Riding.Editor
{
    public sealed partial class DistrictEditorWindow
    {
        [SerializeField] bool showParkingPassage;

        DistrictWalkMap.ParkingCheck ParkingPassage(DistrictBuilding vehicle)
        {
            if (draft.gameObject.scene.isDirty || DistrictRidePreview.Busy) return null;
            var map = AssetDatabase.LoadAssetAtPath<DistrictWalkMap>(DistrictWalkMap.BakedAsset);
            string scene = draft.gameObject.scene.path;
            if (!map || string.IsNullOrEmpty(scene) || File.GetLastWriteTimeUtc(scene).Ticks != map.sourceWriteUtcTicks)
                return null;
            return Array.Find(map.parkingChecks, entry => entry.id == vehicle.id);
        }

        void ShowParkingPassage(DistrictBuilding vehicle)
        {
            bool show = PanelToggle("顯示停放通行檢查", showParkingPassage);
            if (show != showParkingPassage) SceneView.RepaintAll();
            showParkingPassage = show;
            if (!show) return;
            var result = ParkingPassage(vehicle);
            if (result == null)
            {
                PanelNotice("重建街區後，這裡會顯示最新的通行檢查。", MessageType.Info);
                return;
            }
            if (result.overlaps.Length > 0)
                PanelNotice("外框重疊 " + string.Join("、", result.overlaps), MessageType.Warning);
            PanelLabel("步行", result.walking);
            if (result.lanes.Length == 0) PanelLabel("車流", "現有車道的直行路徑有淨空。");
            else foreach (string lane in result.lanes) PanelLabel(lane, EditorStyles.wordWrappedLabel);
        }

        void DrawParkingPassage(DistrictBuilding vehicle)
        {
            if (!showParkingPassage) return;
            var result = ParkingPassage(vehicle);
            if (result?.path is not { Length: > 1 }) return;
            using (new Handles.DrawingScope(new Color(.30f, .90f, .57f)))
                Handles.DrawAAPolyLine(4f, result.path.Select(point => point + Vector3.up * .18f).ToArray());
        }
    }
}
