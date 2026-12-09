using DesktopCompanion.Data;
using UnityEditor;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    [CustomEditor(typeof(EquipmentCommonSettings))]
    public sealed class EquipmentCommonSettingsEditor : Editor
    {
        [MenuItem("Tools/DesktopCompanion/장비 공통 규칙")]
        public static void Open()
        {
            Selection.activeObject = AssetDatabase.LoadAssetAtPath<EquipmentCommonSettings>("Assets/Resources/EquipmentCommonSettings.asset");
            EditorGUIUtility.PingObject(Selection.activeObject);
        }
        public override void OnInspectorGUI()
        {
            EditorGUILayout.HelpBox("모든 티어가 공유하는 레어도 가중치입니다. 주스탯 구간은 20%씩, 간격은 1로 고정됩니다. 저장 후 다음 Play부터 적용합니다.", MessageType.Info);
            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode)) DrawDefaultInspector();
        }
    }
}
