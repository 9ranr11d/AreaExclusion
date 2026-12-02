using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using UnityEngine;
using Verse;

namespace AreaExclusion
{
    // 허가 구역에서 제외 구역들을 뺀 합성 구역. 바닐라 길찾기(AreaSource)는 AreaManager 에 등록된 구역만
    // 비트맵을 만들어 두므로 이 구역도 AllAreas 에 넣는다. 저장할 때는 빼서 세이브에 흔적을 남기지 않는다.
    public class Area_Excluded : Area
    {
        public readonly Area allowed; // null = 제한 없음
        public readonly List<Area> excluded;
        public readonly string key;

        public Area_Excluded(AreaManager manager, Area allowed, List<Area> excluded, string key) : base(manager)
        {
            this.allowed = allowed;
            this.excluded = excluded;
            this.key = key;
            // 새 구역은 아직 어떤 캐시(지역 겹침·길찾기)에도 없으니 격자에 직접 쓴다
            BoolGrid grid = InnerGrid;
            int count = manager.map.cellIndices.NumGridCells;
            for (int i = 0; i < count; i++)
            {
                if (Compute(i))
                {
                    grid[i] = true;
                }
            }
        }

        public override string Label =>
            AreaUtility.AreaAllowedLabel_Area(allowed) + " − " + string.Join(", ", excluded.Select(a => a.Label));

        public override Color Color => allowed?.Color ?? Color.gray;

        public override int ListPriority => 0;

        public override string GetUniqueLoadID() => "AreaExcluded_" + ID;

        public IEnumerable<Area> Sources => allowed == null ? excluded : excluded.Prepend(allowed);

        // 길찾기 추가 비용 격자. 경로 요청이 처음 올 때 만든다. 요청 캐시 키(MapGridRequest)에 customizer 가
        // 참조 비교로 들어가므로 합성 구역 하나당 객체 하나를 계속 재사용해야 한다.
        private ExclusionCostGrid costGrid;

        public ExclusionCostGrid CostGrid => costGrid ?? (costGrid = new ExclusionCostGrid(this));

        // 합성 구역이 AreaManager 에서 빠질 때. 격자 메모리는 진행 중인 길찾기 잡이 읽고 있을 수 있어 여기서 풀지 않는다
        public void Retire() => costGrid?.Retire();

        private bool Compute(int index)
        {
            if (allowed != null && !allowed[index])
            {
                return false;
            }
            for (int i = 0; i < excluded.Count; i++)
            {
                if (excluded[i][index])
                {
                    return false;
                }
            }
            return true;
        }

        // 인덱서 쓰기는 Set 을 거치므로 바뀐 칸만 지역·길찾기 캐시에 통지된다
        public void Recompute(IntVec3 c)
        {
            int index = Map.cellIndices.CellToIndex(c);
            this[index] = Compute(index);
            costGrid?.MarkDirty();
        }

        public void RecomputeAll()
        {
            int count = Map.cellIndices.NumGridCells;
            for (int i = 0; i < count; i++)
            {
                this[i] = Compute(i);
            }
            costGrid?.MarkDirty();
        }
    }

    // 제외 구역 칸에만 얹는 길찾기 추가 비용 (PathRequest.IPathGridCustomizer).
    //
    // 바닐라는 허가 구역 밖 칸에 +600 만 더해서(PathGridJob.Cost_OutsideAllowedArea) 우회로가 충분히 길면
    // 제외 구역을 그대로 가로지른다. 여기서 제외 구역 칸에 큰 비용을 더해 사실상 벽으로 만든다.
    //
    // 스레드 규칙: GetOffsetGrid 는 PathFinderMapData.ParameterizeGridJob 이 메인 스레드에서 부르고, 돌려준
    // NativeArray 는 Burst 잡(PathGridJob)이 워커 스레드에서 다음 ForceCompleteScheduledJobs 까지 읽는다.
    // 그래서 (1) 격자를 고치는 건 GetOffsetGrid 안에서만 — PathFinderTick·FindPathNow 둘 다 그 직전에 잡을
    // 전부 끝내고, 같은 틱에 두 번째로 불릴 땐 dirty 가 이미 내려가 있어 다시 쓰지 않는다. 구역 칸이 바뀌는
    // 시점(Area.Set)에 바로 쓰면 돌고 있는 잡과 겹친다. (2) 메모리는 그 맵의 PathFinder 가 Dispose 될 때
    // (잡을 전부 끝낸 뒤)나 게임을 새로 불러올 때만 푼다.
    public class ExclusionCostGrid : PathRequest.IPathGridCustomizer
    {
        // 제외 구역 칸 하나의 추가 비용. 근거:
        // - PathGridJob 은 custom 값이 10000 이상이면 통행 불가로 보고, PathFinderJob 은 칸의 **합계** 비용이
        //   10000 이상이어도 통행 불가로 본다. 통행 불가가 되면 제외 구역 안에 서 있는 정착민이 못 나오고
        //   강제 명령·구조 등으로 안에 들어가야 할 때 "경로 없음" 이 되므로 합계가 10000 을 넘으면 안 된다.
        // - 같은 칸에 같이 붙을 수 있는 비용: 허가 구역 밖 600 + 아군 함정 800 + 위험 300 + 지형·물건 수백
        //   + 건설 중 400 ≈ 2500 안팎. 2000 이면 합계 4500 안팎이라 여유가 넉넉하다.
        // - 평지 한 칸이 13 이므로 제외 칸 하나(2000+600)가 우회 약 200칸과 맞먹는다(바닐라는 약 46칸).
        //   4000(약 350칸)으로 했다가 2000 으로 낮춤(2026-12-02, 사용자): 우회 거리는 이 정도면 충분하고,
        //   값이 클수록 우회로가 길거나 없을 때 길찾기가 탐색하는 칸이 늘어 무거워진다.
        public const ushort ExcludedCellCost = 2000;

        private static NativeArray<ushort> empty;

        private readonly Area_Excluded composite;
        private NativeArray<ushort> grid;
        private bool dirty = true;
        private bool retired;
        private bool disposed;

        public Map Map => composite.Map;

        public ExclusionCostGrid(Area_Excluded composite)
        {
            this.composite = composite;
            grid = new NativeArray<ushort>(composite.Map.cellIndices.NumGridCells, Allocator.Persistent);
            ExclusionCostGrids.Register(this);
        }

        public void MarkDirty() => dirty = true;

        // 원본 구역이 지워진 뒤에는 다시 계산하지 않는다. 대기 중인 요청은 마지막 격자를 그대로 쓴다
        public void Retire() => retired = true;

        public NativeArray<ushort> GetOffsetGrid()
        {
            if (disposed)
            {
                // 길이 0 이면 PathGridJob 이 custom 을 건너뛴다 (바닐라의 emptyUShortGrid 와 같은 취급)
                if (!empty.IsCreated)
                {
                    empty = new NativeArray<ushort>(0, Allocator.Persistent);
                }
                return empty;
            }
            if (dirty && !retired)
            {
                Rebuild();
            }
            return grid;
        }

        private void Rebuild()
        {
            dirty = false;
            List<Area> excluded = composite.excluded;
            int count = grid.Length;
            for (int i = 0; i < count; i++)
            {
                ushort cost = 0;
                for (int j = 0; j < excluded.Count; j++)
                {
                    if (excluded[j][i])
                    {
                        cost = ExcludedCellCost;
                        break;
                    }
                }
                grid[i] = cost;
            }
        }

        public void Dispose()
        {
            if (!disposed)
            {
                disposed = true;
                grid.Dispose();
            }
        }
    }

    // 만든 비용 격자 전부. NativeArray 는 GC 가 안 치우므로 풀 시점을 여기서 챙긴다.
    public static class ExclusionCostGrids
    {
        private static readonly List<ExclusionCostGrid> all = new List<ExclusionCostGrid>();

        public static void Register(ExclusionCostGrid grid) => all.Add(grid);

        // PathFinder.Dispose 뒤 — 그 맵의 잡은 전부 끝났다
        public static void DisposeFor(Map map)
        {
            for (int i = all.Count - 1; i >= 0; i--)
            {
                if (all[i].Map == map)
                {
                    all[i].Dispose();
                    all.RemoveAt(i);
                }
            }
        }

        public static void Reset()
        {
            foreach (ExclusionCostGrid grid in all)
            {
                grid.Dispose();
            }
            all.Clear();
        }
    }

    // 맵별 합성 구역 캐시. (허가 구역, 제외 구역 집합) 조합 하나당 하나만 만든다.
    public static class CompositeAreas
    {
        private static readonly Dictionary<Map, Dictionary<string, Area_Excluded>> byMap =
            new Dictionary<Map, Dictionary<string, Area_Excluded>>();

        private static readonly Dictionary<Area, List<Area_Excluded>> dependents =
            new Dictionary<Area, List<Area_Excluded>>();

        public static Area_Excluded Get(Map map, Area allowed, List<Area> excluded)
        {
            string key = (allowed?.ID ?? -1) + "|" + string.Join(",", excluded.Select(a => a.ID).OrderBy(id => id));
            if (!byMap.TryGetValue(map, out var dict))
            {
                dict = new Dictionary<string, Area_Excluded>();
                byMap[map] = dict;
            }
            if (!dict.TryGetValue(key, out var comp))
            {
                comp = new Area_Excluded(map.areaManager, allowed, new List<Area>(excluded), key);
                map.areaManager.AllAreas.Add(comp);
                dict[key] = comp;
                foreach (Area source in comp.Sources)
                {
                    if (!dependents.TryGetValue(source, out var list))
                    {
                        list = new List<Area_Excluded>();
                        dependents[source] = list;
                    }
                    list.Add(comp);
                }
            }
            return comp;
        }

        public static void Notify_CellChanged(Area area, IntVec3 c)
        {
            if (dependents.Count == 0 || !dependents.TryGetValue(area, out var list))
            {
                return;
            }
            for (int i = 0; i < list.Count; i++)
            {
                list[i].Recompute(c);
            }
        }

        public static void Notify_AllChanged(Area area)
        {
            if (dependents.TryGetValue(area, out var list))
            {
                foreach (Area_Excluded comp in list)
                {
                    comp.RecomputeAll();
                }
            }
        }

        public static void Notify_AreaRemoved(Area area)
        {
            if (dependents.TryGetValue(area, out var list))
            {
                foreach (Area_Excluded comp in list.ToList())
                {
                    Remove(comp);
                }
            }
        }

        public static void Notify_MapRemoved(Map map)
        {
            if (byMap.TryGetValue(map, out var dict))
            {
                foreach (Area_Excluded comp in dict.Values.ToList())
                {
                    Remove(comp);
                }
                byMap.Remove(map);
            }
        }

        public static void Reset()
        {
            byMap.Clear();
            dependents.Clear();
        }

        private static void Remove(Area_Excluded comp)
        {
            comp.Retire();
            comp.Map.areaManager.AllAreas.Remove(comp);
            if (byMap.TryGetValue(comp.Map, out var dict))
            {
                dict.Remove(comp.key);
            }
            foreach (Area source in comp.Sources)
            {
                if (dependents.TryGetValue(source, out var list))
                {
                    list.Remove(comp);
                    if (list.Count == 0)
                    {
                        dependents.Remove(source);
                    }
                }
            }
            Exclusions.version++;
        }
    }

    public class ExclusionData
    {
        public readonly Dictionary<Map, List<Area>> byMap = new Dictionary<Map, List<Area>>();

        public int cacheVersion = -1;
        public Map cacheMap;
        public Area cacheAllowed;
        public Area_Excluded cacheComposite;
    }

    // 정착민별·맵별 제외 구역. Pawn_PlayerSettings 에 필드를 못 붙이니 옆 사전에 둔다.
    // 빈 목록은 남기지 않는다 — 사전에 있으면 제외 구역이 하나 이상 있다는 뜻.
    public static class Exclusions
    {
        // 제외 목록이나 합성 구역이 바뀔 때마다 올려서 정착민별 캐시를 무효화한다
        public static int version;

        private static readonly Dictionary<Pawn_PlayerSettings, ExclusionData> table =
            new Dictionary<Pawn_PlayerSettings, ExclusionData>();

        private static readonly AccessTools.FieldRef<Pawn_PlayerSettings, Pawn> pawnRef =
            AccessTools.FieldRefAccess<Pawn_PlayerSettings, Pawn>("pawn");

        public static Pawn PawnOf(Pawn_PlayerSettings settings) => pawnRef(settings);

        public static List<Area> For(Pawn pawn)
        {
            Map map = pawn.MapHeld;
            if (pawn.playerSettings == null || map == null || !table.TryGetValue(pawn.playerSettings, out var data))
            {
                return null;
            }
            return data.byMap.TryGetValue(map, out var list) ? list : null;
        }

        public static bool IsExcluded(Pawn pawn, Area area) => For(pawn)?.Contains(area) ?? false;

        public static void SetExcluded(Pawn pawn, Area area, bool excluded)
        {
            if (excluded == IsExcluded(pawn, area))
            {
                return;
            }
            if (excluded)
            {
                if (!table.TryGetValue(pawn.playerSettings, out var data))
                {
                    data = new ExclusionData();
                    table[pawn.playerSettings] = data;
                }
                if (!data.byMap.TryGetValue(area.Map, out var list))
                {
                    list = new List<Area>();
                    data.byMap[area.Map] = list;
                }
                list.Add(area);
            }
            else
            {
                RemoveWhere(pawn.playerSettings, (map, a) => a == area);
            }
            version++;
            InterruptIfOutside(pawn);
        }

        public static bool ClearAll(Pawn pawn)
        {
            Map map = pawn.MapHeld;
            if (map == null || For(pawn) == null)
            {
                return false;
            }
            RemoveWhere(pawn.playerSettings, (m, a) => m == map);
            version++;
            return true;
        }

        public static void Notify_AreaRemoved(Pawn_PlayerSettings settings, Area area)
        {
            if (RemoveWhere(settings, (map, a) => a == area))
            {
                version++;
            }
        }

        public static void Notify_MapRemoved(Pawn_PlayerSettings settings, Map map)
        {
            if (RemoveWhere(settings, (m, a) => m == map))
            {
                version++;
            }
        }

        private static bool RemoveWhere(Pawn_PlayerSettings settings, System.Func<Map, Area, bool> match)
        {
            if (!table.TryGetValue(settings, out var data))
            {
                return false;
            }
            bool removed = false;
            foreach (Map map in data.byMap.Keys.ToList())
            {
                List<Area> list = data.byMap[map];
                removed |= list.RemoveAll(a => match(map, a)) > 0;
                if (list.Count == 0)
                {
                    data.byMap.Remove(map);
                }
            }
            if (data.byMap.Count == 0)
            {
                table.Remove(settings);
            }
            return removed;
        }

        // 바닐라가 고른 허가 구역(null 포함)에 제외 구역을 적용한 결과. 게터가 매우 자주 불리므로 캐시한다.
        public static Area Effective(Pawn_PlayerSettings settings, Area vanilla)
        {
            if (table.Count == 0 || !table.TryGetValue(settings, out var data))
            {
                return vanilla;
            }
            Map map = pawnRef(settings).MapHeld;
            if (map == null || !data.byMap.TryGetValue(map, out var list))
            {
                return vanilla;
            }
            if (data.cacheVersion != version || data.cacheMap != map || data.cacheAllowed != vanilla)
            {
                // 로딩 중에는 맵·ID 관리자가 덜 준비돼 있으니 합성 구역을 만들지 않는다
                if (Current.ProgramState != ProgramState.Playing)
                {
                    return vanilla;
                }
                data.cacheComposite = CompositeAreas.Get(map, vanilla, list);
                data.cacheVersion = version;
                data.cacheMap = map;
                data.cacheAllowed = vanilla;
            }
            // 허가 구역이 전부 제외되면 바닐라는 빈 구역을 "제한 없음" 으로 취급하므로, 그때는 제외를 무시한다
            return data.cacheComposite.TrueCount > 0 ? data.cacheComposite : vanilla;
        }

        public static void InterruptIfOutside(Pawn pawn)
        {
            if (!pawn.Spawned || pawn.Drafted || pawn.jobs?.curJob == null)
            {
                return;
            }
            Area area = pawn.playerSettings.EffectiveAreaRestrictionInPawnCurrentMap;
            if (area != null && area.TrueCount > 0 && pawn.jobs.curJob.AnyTargetOutsideArea(area))
            {
                pawn.jobs.EndCurrentJob(Verse.AI.JobCondition.InterruptForced);
            }
        }

        public static void ExposeData(Pawn_PlayerSettings settings)
        {
            List<Map> maps = null;
            List<Area> areas = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                // 제외 구역이 없으면 노드 자체를 쓰지 않는다 — 모드를 빼도 세이브가 바닐라 그대로
                if (!table.TryGetValue(settings, out var data))
                {
                    return;
                }
                maps = new List<Map>();
                areas = new List<Area>();
                foreach (var kv in data.byMap)
                {
                    foreach (Area area in kv.Value)
                    {
                        maps.Add(kv.Key);
                        areas.Add(area);
                    }
                }
            }
            Scribe_Collections.Look(ref maps, "aex_excludedMaps", LookMode.Reference);
            Scribe_Collections.Look(ref areas, "aex_excludedAreas", LookMode.Reference);
            // 참조 목록은 이 단계에서만 풀린 값이 지역 변수로 돌아온다(지역 변수는 단계마다 새로 null)
            if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs && maps != null && areas != null)
            {
                table.Remove(settings);
                var data = new ExclusionData();
                for (int i = 0; i < maps.Count && i < areas.Count; i++)
                {
                    // 사라진 맵·구역은 null 로 들어오므로 건너뛴다
                    if (maps[i] == null || areas[i] == null)
                    {
                        continue;
                    }
                    if (!data.byMap.TryGetValue(maps[i], out var list))
                    {
                        list = new List<Area>();
                        data.byMap[maps[i]] = list;
                    }
                    if (!list.Contains(areas[i]))
                    {
                        list.Add(areas[i]);
                    }
                }
                if (data.byMap.Count > 0)
                {
                    table[settings] = data;
                }
                version++;
            }
        }

        public static void Reset()
        {
            table.Clear();
            version++;
        }
    }
}
