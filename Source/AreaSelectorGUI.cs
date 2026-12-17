using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace AreaExclusion
{
    // 배정 탭·정착민 정보의 구역 버튼. 바닐라 DoAreaSelector 를 그대로 옮기고 Shift+클릭 제외만 더했다.
    // 버튼 배치(DoAllowedAreaSelectors)는 바닐라 그대로라 칸 수가 늘거나 스크롤이 생기지 않는다.
    [HarmonyPatch(typeof(AreaAllowedGUI), "DoAreaSelector")]
    public static class Patch_DoAreaSelector
    {
        private enum DragMode
        {
            None,
            Allow,
            Exclude,
            Unexclude
        }

        private static DragMode drag;

        private static readonly Color ExcludedShade = new Color(0f, 0f, 0f, 0.55f);
        private static readonly Color ExcludedLine = new Color(0.95f, 0.25f, 0.2f);

        public static bool Prefix(Rect rect, Pawn p, Area area)
        {
            DoAreaSelector(rect, p, area);
            return false;
        }

        private static void DoAreaSelector(Rect rect, Pawn p, Area area)
        {
            MouseoverSounds.DoRegion(rect);
            rect = rect.ContractedBy(1f);
            GUI.DrawTexture(rect, (area != null) ? area.ColorTexture : BaseContent.GreyTex);
            bool excluded = area != null && Exclusions.IsExcluded(p, area);
            if (excluded)
            {
                Widgets.DrawBoxSolid(rect, ExcludedShade);
            }
            Text.Anchor = TextAnchor.MiddleLeft;
            string text = AreaUtility.AreaAllowedLabel_Area(area);
            Rect labelRect = rect;
            labelRect.xMin += 3f;
            labelRect.yMin += 2f;
            Widgets.Label(labelRect, text);
            if (excluded)
            {
                Widgets.DrawLine(new Vector2(rect.x, rect.yMax), new Vector2(rect.xMax, rect.y), ExcludedLine, 2f);
                GUI.color = ExcludedLine;
                Widgets.DrawBox(rect, 2);
                GUI.color = Color.white;
            }
            Area current = p.playerSettings.AreaRestrictionInPawnCurrentMap;
            if (current == area)
            {
                Widgets.DrawBox(rect, 2);
            }
            if (Event.current.rawType == EventType.MouseUp && Event.current.button == 0)
            {
                drag = DragMode.None;
            }
            if (!Input.GetMouseButton(0) && Event.current.type != EventType.MouseDown)
            {
                drag = DragMode.None;
            }
            if (Mouse.IsOver(rect))
            {
                // 현재 허가 구역에 올리면 제외가 적용된 실제 범위를 보여 준다
                if (area != null && area == current && Exclusions.For(p) != null)
                {
                    p.playerSettings.EffectiveAreaRestrictionInPawnCurrentMap?.MarkForDraw();
                }
                else
                {
                    area?.MarkForDraw();
                }
                if (Event.current.type == EventType.MouseDown && Event.current.button == 0)
                {
                    drag = DragMode.Allow;
                    if (Event.current.shift)
                    {
                        drag = DragMode.None;
                        if (area == null)
                        {
                            bool cleared = false;
                            foreach (Pawn t in Targets(p))
                            {
                                cleared |= Exclusions.ClearAll(t);
                            }
                            if (cleared)
                            {
                                SoundDefOf.Checkbox_TurnedOff.PlayOneShotOnCamera();
                            }
                        }
                        else if (area == current)
                        {
                            SoundDefOf.ClickReject.PlayOneShotOnCamera();
                        }
                        else
                        {
                            // 처음 누른 버튼의 상태로 방향을 정하고, 끌고 지나가는 버튼에 같은 방향을 적용한다
                            drag = excluded ? DragMode.Unexclude : DragMode.Exclude;
                        }
                    }
                }
                // 칠하기는 이 칸에서 막 누른 순간(MouseDown)과 누른 채 끄는 중(MouseDrag)에만.
                // 예전엔 Repaint 마다 drag 상태만 보고 적용해서, 상태가 남으면 칸 위에 마우스만 올려도
                // 선택 전원의 허가 구역이 바뀌었다(2026-12-17 사용자 보고: 여러 명 선택 후 구역이 주거구역으로 바뀜)
                EventType et = Event.current.type;
                bool paintEvent = et == EventType.MouseDown || et == EventType.MouseDrag;
                if (!paintEvent || Event.current.button != 0)
                {
                    // 그리기만
                }
                else switch (drag)
                {
                    case DragMode.Allow:
                        if (current != area)
                        {
                            // 선택 전원에 같은 허가 구역(다른 맵 폰은 그 맵 구역이 아니므로 건너뜀. "제한 없음"은 모두)
                            foreach (Pawn t in Targets(p))
                            {
                                if (area == null || t.MapHeld == area.Map)
                                {
                                    t.playerSettings.AreaRestrictionInPawnCurrentMap = area;
                                }
                            }
                            SoundDefOf.Designate_DragStandard_Changed_NoCam.PlayOneShotOnCamera();
                        }
                        break;
                    case DragMode.Exclude:
                        if (area != null && area != current && !excluded)
                        {
                            foreach (Pawn t in Targets(p))
                            {
                                // 그 폰의 허가 구역 자체는 제외할 수 없다(클릭한 폰과 같은 규칙)
                                if (t.MapHeld == area.Map && t.playerSettings.AreaRestrictionInPawnCurrentMap != area)
                                {
                                    Exclusions.SetExcluded(t, area, true);
                                }
                            }
                            SoundDefOf.Checkbox_TurnedOn.PlayOneShotOnCamera();
                        }
                        break;
                    case DragMode.Unexclude:
                        if (excluded)
                        {
                            foreach (Pawn t in Targets(p))
                            {
                                Exclusions.SetExcluded(t, area, false);
                            }
                            SoundDefOf.Checkbox_TurnedOff.PlayOneShotOnCamera();
                        }
                        break;
                }
            }
            Text.Anchor = TextAnchor.UpperLeft;
            string tip = text;
            if (excluded)
            {
                tip += "\n" + "AreaExclusion_Excluded".Translate().Colorize(ExcludedLine);
            }
            tip += "\n\n" + (area == null ? "AreaExclusion_TipClear" : "AreaExclusion_Tip").Translate();
            TooltipHandler.TipRegion(rect, tip);
        }

        // 구역 조작(허가 구역 지정·제외)을 받을 폰들. 클릭한 폰이 선택돼 있고 둘 이상 골랐으면 선택된 정착민 전원(구역을 쓰는 폰만),
        // 아니면 클릭한 폰 하나 — 선택과 무관한 행을 누르면 예전처럼 그 폰만 바뀐다.
        // 방향(제외/해제)은 클릭한 폰의 상태로 정해지고, 다른 폰은 이미 그 상태면 그대로 둔다(SetExcluded 가 같은 값은 무시).
        private static readonly List<Pawn> targets = new List<Pawn>();

        private static List<Pawn> Targets(Pawn p)
        {
            targets.Clear();
            Selector sel = Find.Selector;
            if (sel != null && sel.NumSelected > 1 && sel.IsSelected(p))
            {
                foreach (object o in sel.SelectedObjectsListForReading)
                {
                    if (o is Pawn t && t.playerSettings != null && t.playerSettings.SupportsAllowedAreas)
                    {
                        targets.Add(t);
                    }
                }
            }
            if (!targets.Contains(p))
            {
                targets.Add(p);
            }
            return targets;
        }
    }
}
