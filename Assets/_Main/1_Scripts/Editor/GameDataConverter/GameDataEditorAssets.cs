using System;
using System.Collections.Generic;
using System.Linq;
using DesktopCompanion.Data;
using DesktopCompanion.Views;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace DesktopCompanion.EditorTools
{
    internal static class GameDataEditorAssets
    {
        private const string Preload = "preload";

        public static AddressableAssetEntry Find(string address)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            return settings == null ? null : settings.groups.Where(g => g != null).SelectMany(g => g.entries)
                .FirstOrDefault(e => e.address == address);
        }

        public static List<string> Validate(GameData data)
        {
            var warnings = new List<string>();
            if (data is not ItemData && data is not BattleFishData) return warnings;
            string[] usages = data is ItemData_Fish ? new[] { AssetUsage.Icon, AssetUsage.Model }
                : data is BattleFishData ? new[] { AssetUsage.Model } : new[] { AssetUsage.Icon };
            foreach (string usage in usages)
            {
                string key = AssetKeys.Of(data, usage);
                AddressableAssetEntry entry = Find(key);
                if (entry == null) warnings.Add($"{key}: 등록된 에셋이 없습니다.");
                else if (!entry.labels.Contains(Preload)) warnings.Add($"{key}: preload 라벨이 없습니다.");
            }
            return warnings;
        }

        /// <summary>등록된 에셋을 공유하거나 신규 에셋을 규약 키로 등록한다. 기존 주소는 바꾸지 않는다.</summary>
        public static void Connect(GameData data, UnityEngine.Object asset, string usage)
        {
            if (asset == null || !EditorUtility.IsPersistent(asset)) throw new InvalidOperationException("Project의 에셋을 선택하세요.");
            string path = AssetDatabase.GetAssetPath(asset);
            if (usage == AssetUsage.Icon)
            {
                if (asset is not Sprite) throw new InvalidOperationException("아이콘에는 Sprite가 필요합니다.");
                if (AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().Count() > 1)
                    throw new InvalidOperationException("여러 Sprite가 든 텍스처는 이 도구에서 등록할 수 없습니다. Sprite Mode가 Single인 별도 아이콘을 사용하세요.");
            }
            else if (asset is not GameObject || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("모델에는 Project의 prefab을 선택하세요.");
            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null || settings.DefaultGroup == null) throw new InvalidOperationException("Addressables Groups에서 기본 설정/그룹을 먼저 만드세요.");
            string guid = AssetDatabase.AssetPathToGUID(path);
            AddressableAssetEntry existing = settings.FindAssetEntry(guid);
            string suffix = "_" + usage;
            string address = AssetKeys.Of(data, usage);
            if (existing != null)
            {
                if (!existing.address.EndsWith(suffix, StringComparison.Ordinal) || existing.address.Length <= suffix.Length)
                    throw new InvalidOperationException($"기존 주소 '{existing.address}'는 {suffix} 규약이 아닙니다. 주소를 직접 정리한 뒤 연결하세요.");
                address = existing.address;
            }
            AddressableAssetEntry collision = Find(address);
            if (collision != null && collision.guid != guid) throw new InvalidOperationException($"{address} 주소에 이미 다른 에셋이 있습니다. 에셋 키 베이스를 바꾸세요.");
            Undo.RecordObject(settings, "데이터 에셋 연결");
            Undo.RecordObject(existing?.parentGroup ?? settings.DefaultGroup, "데이터 에셋 연결");
            AddressableAssetEntry entry = existing ?? settings.CreateOrMoveEntry(guid, settings.DefaultGroup);
            if (existing == null) entry.address = address;
            settings.AddLabel(Preload);
            entry.SetLabel(Preload, true);
            // 동일 에셋을 다른 ID에서 사용해도 원래 주소를 유지한다.
            var serialized = new SerializedObject(data);
            serialized.FindProperty("m_assetKey").stringValue = address.Substring(0, address.Length - suffix.Length);
            serialized.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(settings);
            EditorUtility.SetDirty(entry.parentGroup);
            AssetDatabase.SaveAssets();
        }
    }
}
