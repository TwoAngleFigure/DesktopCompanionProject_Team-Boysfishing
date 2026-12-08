using System;
using System.Collections.Generic;
using System.Linq;
using DesktopCompanion.Data;
using DesktopCompanion.Entities;
using UnityEngine;

namespace DesktopCompanion.Systems
{
    /// <summary>
    /// 플레이어 기본값과 장착 효과를 계산하여 반환한다. 저장·결과 보관·알림은 PlayerSystem_New이 담당한다.
    /// PlayerData_New의 수식 문자열을 주스탯으로 계산하고, 장착 보정을 적용한다.
    /// </summary>
    public class StatSystem : SystemBase
    {
        // 기본 계수 미확정: 수식이 없을 때는 이전 합의대로 세부스탯 기본값을 유지한다.
        private const string DefaultDetailFormula = "BaseValue";
        private readonly Dictionary<string, StatFormulaEvaluator> m_formulaCache = new();
        private readonly HashSet<string> m_formulaWarnings = new();

        /// <summary>
        /// 현재 입력에서 전체 항목을 계산하여 반환한다. 결과 보관과 변경 알림은 PlayerSystem_New이 담당한다.
        /// </summary>
        public bool TryCalculateStats(EntityHandle playerHandle, int bonusInventorySize, out StatCalculationResult result)
        {
            result = null;
            var player = EntityManager?.Get<Entity_Player_New>(playerHandle);
            if (player == null)
            {
                return false;
            }

            var calculated = CreateBaseStats(player.BaseData);
            if (!TryCollectModifiers(player, out var modifiers)) return false;
            calculated.Str = Apply(player.Str, PlayerStat_New.Str, modifiers);
            calculated.Tec = Apply(player.Tec, PlayerStat_New.Tec, modifiers);
            calculated.Luk = Apply(player.Luk, PlayerStat_New.Luk, modifiers);
            ApplyMainStatFormulas(player.BaseData, calculated);
            ApplyDetailModifiers(calculated, modifiers);
            calculated.InventorySize += bonusInventorySize;
            if (new[] { calculated.Str, calculated.Tec, calculated.Luk, calculated.HealthPoint, calculated.AttackPoint,
                calculated.FlatAttackPoint, calculated.ArmorPenetration, calculated.MultiHitChance,
                calculated.CriticalChance, calculated.CriticalDamage, calculated.CCDuration, calculated.BiteTime,
                calculated.HookingTiming, calculated.SizeModifier, calculated.RarityProbability,
                calculated.GoldGettingMultiply, calculated.MapMovementSpeedPerTime }.Any(x => float.IsNaN(x) || float.IsInfinity(x))) return false;
            result = calculated;
            return true;
        }

        private static StatCalculationResult CreateBaseStats(PlayerData_New data)
        {
            return new StatCalculationResult
            {
                HealthPoint = data.HealthPoint,
                AttackPoint = data.AttackPoint,
                FlatAttackPoint = data.FlatAttackPoint,
                ArmorPenetration = data.ArmorPenetration,
                MultiHitChance = data.MultiHitChance,
                CriticalChance = data.CriticalChance,
                CriticalDamage = data.CriticalDamage,
                CCDuration = data.CCDuration,
                BiteTime = data.BiteTime,
                HookingTiming = data.HookingTiming,
                SizeModifier = data.SizeModifier,
                RarityProbability = data.RarityProbability,
                GoldGettingMultiply = data.BaseGoldGettingMultiply,
                MapMovementSpeedPerTime = data.BaseMapMovementSpeedPerTime,
                InventorySize = data.BaseInventorySize
            };
        }

        private void ApplyMainStatFormulas(PlayerData_New data, StatCalculationResult result)
        {
            var formulas = new Dictionary<PlayerStat_New, string>();
            foreach (StatFormula definition in data.StatFormulas)
            {
                if (definition == null) continue;
                if (!IsDetailStat(definition.Stat))
                {
                    WarnFormulaOnce(definition.Stat, definition.Formula, "주스탯 수식 대상이 아닌 항목입니다.");
                    continue;
                }
                if (formulas.ContainsKey(definition.Stat))
                {
                    WarnFormulaOnce(definition.Stat, definition.Formula, "중복 수식은 무시하고 첫 번째 정의를 사용합니다.");
                    continue;
                }
                formulas.Add(definition.Stat, definition.Formula);
            }

            result.HealthPoint = CalculateDetailStat(result, formulas, PlayerStat_New.HealthPoint, result.HealthPoint);
            result.AttackPoint = CalculateDetailStat(result, formulas, PlayerStat_New.AttackPoint, result.AttackPoint);
            result.FlatAttackPoint = CalculateDetailStat(result, formulas, PlayerStat_New.FlatAttackPoint, result.FlatAttackPoint);
            result.ArmorPenetration = CalculateDetailStat(result, formulas, PlayerStat_New.ArmorPenetration, result.ArmorPenetration);
            result.MultiHitChance = CalculateDetailStat(result, formulas, PlayerStat_New.MultiHitChance, result.MultiHitChance);
            result.CriticalChance = CalculateDetailStat(result, formulas, PlayerStat_New.CriticalChance, result.CriticalChance);
            result.CriticalDamage = CalculateDetailStat(result, formulas, PlayerStat_New.CriticalDamage, result.CriticalDamage);
            result.CCDuration = CalculateDetailStat(result, formulas, PlayerStat_New.CCDuration, result.CCDuration);
            result.BiteTime = CalculateDetailStat(result, formulas, PlayerStat_New.BiteTime, result.BiteTime);
            result.HookingTiming = CalculateDetailStat(result, formulas, PlayerStat_New.HookingTiming, result.HookingTiming);
            result.SizeModifier = CalculateDetailStat(result, formulas, PlayerStat_New.SizeModifier, result.SizeModifier);
            result.RarityProbability = CalculateDetailStat(result, formulas, PlayerStat_New.RarityProbability, result.RarityProbability);
        }

        private float CalculateDetailStat(StatCalculationResult player, Dictionary<PlayerStat_New, string> formulas, PlayerStat_New stat, float baseValue)
        {
            formulas.TryGetValue(stat, out string expression);
            if (string.IsNullOrWhiteSpace(expression))
            {
                WarnFormulaOnce(stat, expression, "수식이 없어 기본 수식을 사용합니다.");
            }
            else if (TryEvaluateFormula(expression.Trim(), player, baseValue, out float value, out string error))
            {
                return value;
            }
            else
            {
                WarnFormulaOnce(stat, expression, $"수식 적용 실패: {error} 기본 수식을 사용합니다.");
            }

            if (TryEvaluateFormula(DefaultDetailFormula, player, baseValue, out float fallback, out string fallbackError)) return fallback;
            WarnFormulaOnce(stat, DefaultDetailFormula, $"기본 수식 적용 실패: {fallbackError} 원본 기본값을 유지합니다.");
            return baseValue;
        }

        private bool TryEvaluateFormula(string expression, StatCalculationResult player, float baseValue, out float value, out string error)
        {
            value = 0f;
            if (!m_formulaCache.TryGetValue(expression, out StatFormulaEvaluator evaluator))
            {
                if (!StatFormulaEvaluator.TryCompile(expression, out evaluator, out error)) return false;
                m_formulaCache.Add(expression, evaluator);
            }
            return evaluator.TryEvaluate(player.Str, player.Tec, player.Luk, baseValue, out value, out error);
        }

        private void WarnFormulaOnce(PlayerStat_New stat, string expression, string reason)
        {
            string key = $"{stat}|{expression}|{reason}";
            if (m_formulaWarnings.Add(key)) Debug.LogWarning($"[StatSystem] {stat}: {reason} 수식: {expression}");
        }

        private static bool IsDetailStat(PlayerStat_New stat)
        {
            switch (stat)
            {
                case PlayerStat_New.HealthPoint:
                case PlayerStat_New.AttackPoint:
                case PlayerStat_New.FlatAttackPoint:
                case PlayerStat_New.ArmorPenetration:
                case PlayerStat_New.MultiHitChance:
                case PlayerStat_New.CriticalChance:
                case PlayerStat_New.CriticalDamage:
                case PlayerStat_New.CCDuration:
                case PlayerStat_New.BiteTime:
                case PlayerStat_New.HookingTiming:
                case PlayerStat_New.SizeModifier:
                case PlayerStat_New.RarityProbability:
                    return true;
                default:
                    return false;
            }
        }

        private bool TryCollectModifiers(Entity_Player_New player, out List<StatModifier_New> result)
        {
            result = new List<StatModifier_New>();
            foreach (EntityHandle handle in player.Equipped.Values)
            {
                if (handle.Value == Guid.Empty) continue;
                Entity entity = EntityManager.Get(handle);
                if (entity is Entity_Equipment_New equipment)
                {
                    if (!EquipmentRule.TryGetEffects(equipment.State, out var effects, out _)) return false;
                    if (effects.Main is MainStatValue main)
                    {
                        PlayerStat_New target = main.Kind switch { MainStatKind.Str => PlayerStat_New.Str,
                            MainStatKind.Tec => PlayerStat_New.Tec, MainStatKind.Luk => PlayerStat_New.Luk,
                            _ => throw new InvalidOperationException("장비 주스탯 종류가 유효하지 않습니다.") };
                        result.Add(new StatModifier_New(target, ModifierOperation_New.Add, main.Value));
                    }
                    result.AddRange(effects.Modifiers);
                    continue;
                }
                StatModifier[] legacy = entity is Entity_Equipment old ? old.CurrentModifiers
                    : entity is Entity_Consumables consumable ? consumable.ItemData?.Modifiers : null;
                if (legacy == null) continue;
                foreach (var modifier in legacy)
                    if (modifier != null && LegacyStatModifierAdapter.TryConvert(modifier,out var converted)) result.Add(converted);
            }
            return result.All(x => !float.IsNaN(x.Value) && !float.IsInfinity(x.Value)
                && Enum.IsDefined(typeof(PlayerStat_New),x.Stat) && Enum.IsDefined(typeof(ModifierOperation_New),x.Operation));
        }

        private static float Apply(float value, PlayerStat_New target, IEnumerable<StatModifier_New> modifiers)
        {
            double add = 0, percent = 0;
            foreach (var modifier in modifiers.Where(x => x.Stat == target))
                if (modifier.Operation == ModifierOperation_New.Add) add += modifier.Value;
                else percent += modifier.Value;
            return (float)(((double)value + add) * (1 + percent / 100));
        }

        private static void ApplyDetailModifiers(StatCalculationResult result, IEnumerable<StatModifier_New> modifiers)
        {
            result.HealthPoint = Apply(result.HealthPoint, PlayerStat_New.HealthPoint, modifiers);
            result.AttackPoint = Apply(result.AttackPoint, PlayerStat_New.AttackPoint, modifiers);
            result.FlatAttackPoint = Apply(result.FlatAttackPoint, PlayerStat_New.FlatAttackPoint, modifiers);
            result.ArmorPenetration = Apply(result.ArmorPenetration, PlayerStat_New.ArmorPenetration, modifiers);
            result.MultiHitChance = Apply(result.MultiHitChance, PlayerStat_New.MultiHitChance, modifiers);
            result.CriticalChance = Apply(result.CriticalChance, PlayerStat_New.CriticalChance, modifiers);
            result.CriticalDamage = Apply(result.CriticalDamage, PlayerStat_New.CriticalDamage, modifiers);
            result.CCDuration = Apply(result.CCDuration, PlayerStat_New.CCDuration, modifiers);
            result.BiteTime = Apply(result.BiteTime, PlayerStat_New.BiteTime, modifiers);
            result.HookingTiming = Apply(result.HookingTiming, PlayerStat_New.HookingTiming, modifiers);
            result.SizeModifier = Apply(result.SizeModifier, PlayerStat_New.SizeModifier, modifiers);
            result.RarityProbability = Apply(result.RarityProbability, PlayerStat_New.RarityProbability, modifiers);
            result.GoldGettingMultiply = Apply(result.GoldGettingMultiply, PlayerStat_New.GoldGettingMultiply, modifiers);
            result.MapMovementSpeedPerTime = Apply(result.MapMovementSpeedPerTime, PlayerStat_New.MapMovementSpeedPerTime, modifiers);
            double size = Apply(result.InventorySize, PlayerStat_New.InventorySize, modifiers);
            result.InventorySize = (int)Math.Max(0,Math.Min(int.MaxValue,Math.Floor(size)));
        }
    }
}
