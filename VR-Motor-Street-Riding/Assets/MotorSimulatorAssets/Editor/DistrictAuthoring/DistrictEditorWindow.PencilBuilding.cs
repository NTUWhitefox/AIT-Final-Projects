using System;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;

namespace AIT.Riding.Editor
{
    public sealed partial class DistrictEditorWindow
    {
        static readonly string[] PencilWindows = { "原有側牆", "單列樓梯窗", "兩列橫窗", "錯落高低窗" };
        static readonly string[] PencilDetails = { "牆腳青苔", "張貼海報", "牆面塗鴉" };
        static readonly string[] PencilSigns = { "原有招牌", "單面橫招", "橫招與側掛", "大小雙橫招", "無招牌", "隨機搭配" };
        static readonly string[] PencilAwningPresets = { "原色", "墨綠", "灰藍", "磚紅", "沙色", "自訂 RGB" };
        static readonly Color32[] PencilAwningColours = { default, new(67, 108, 91, 255), new(90, 111, 132, 255),
            new(134, 83, 72, 255), new(169, 151, 118, 255) };
        [SerializeField] bool pencilAppearanceExpanded = true;

        void ShowPencilAppearance(DistrictBuilding building)
        {
            pencilAppearanceExpanded = PanelFoldout(pencilAppearanceExpanded, "窄面樓裝飾");
            if (!pencilAppearanceExpanded) return;
            var look = building.pencilAppearance;
            PanelLabel("左、右以站在街上面向店面為準。", EditorStyles.wordWrappedLabel);
            look.left = Wall("左側牆", look.left);
            look.right = Wall("右側牆", look.right);

            PanelLabel("正面店面", EditorStyles.boldLabel);
            int preset = Array.IndexOf(PencilAwningColours, look.awning);
            if (preset < 0) preset = PencilAwningPresets.Length - 1;
            int picked = PanelPopup("遮棚配色", preset, PencilAwningPresets);
            if (picked != preset && picked < PencilAwningColours.Length) look.awning = PencilAwningColours[picked];
            Color current = look.awning.a == 0 ? DistrictPencilBuilding.DefaultAwning : (Color)look.awning;
            var colour = EditorGUI.ColorField(PanelField("遮棚 RGB"), GUIContent.none, current, true, false, false);
            if (!colour.Equals(current)) look.awning = colour;

            look.signs = (DistrictPencilSigns)PanelPopup("招牌編排", (int)look.signs, PencilSigns);
            if (look.signs == DistrictPencilSigns.Random)
                PanelLabel("這棟的搭配", PencilSigns[(int)DistrictPencilBuilding.ResolveSigns(look.signs, building.id)]);
            if (!look.Equals(building.pencilAppearance)) Edit("調整窄面樓裝飾", () => building.pencilAppearance = look);
            return;

            DistrictPencilWall Wall(string title, DistrictPencilWall wall)
            {
                PanelLabel(title, EditorStyles.boldLabel);
                wall.windows = (DistrictPencilWindows)PanelPopup("窗戶編排", (int)wall.windows, PencilWindows);
                int selected = PanelMask("側牆裝飾", (int)wall.details, PencilDetails);
                wall.details = (DistrictPencilWallDetails)(selected & ((1 << PencilDetails.Length) - 1));
                return wall;
            }
        }
    }
}
