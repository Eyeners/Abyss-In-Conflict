using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal sealed class DeviceCatalogMaterials
    {
        private sealed class Stock
        {
            internal readonly ItemPrefab Prefab;
            internal readonly List<Item> Physical = new();
            internal int Stored;
            internal Stock(ItemPrefab prefab) => Prefab = prefab;
        }

        private readonly List<Stock> goods = new();
        private readonly Dictionary<UpgradeResourceCost, (int Total, int[] Matches)> costs = new();

        internal static DeviceCatalogMaterials From(IEnumerable<Item> physical, IReadOnlyDictionary<Identifier, int> virtualStock)
        {
            var result = new DeviceCatalogMaterials();
            var byId = new Dictionary<Identifier, Stock>();
            Stock Add(ItemPrefab prefab)
            {
                if (byId.TryGetValue(prefab.Identifier, out var entry)) return entry;
                entry = new Stock(prefab);
                byId.Add(prefab.Identifier, entry);
                result.goods.Add(entry);
                return entry;
            }

            foreach (var item in physical.Distinct())
                if (item is { Removed: false, IsInRemoveQueue: false } && item.Prefab != null)
                    Add(item.Prefab).Physical.Add(item);
            foreach (var (id, count) in virtualStock)
                if (count > 0 && ItemPrefab.Prefabs.TryGet(id, out var prefab)) Add(prefab).Stored = count;
            return result;
        }

        private (int Total, int[] Matches) Match(UpgradeResourceCost cost)
        {
            if (costs.TryGetValue(cost, out var existing)) return existing;
            long total = 0;
            var matches = new List<int>();
            for (int i = 0; i < goods.Count; i++)
            {
                var entry = goods[i];
                if (!cost.MatchesItem(entry.Prefab)) continue;
                total += (long)entry.Physical.Count + entry.Stored;
                matches.Add(i);
            }
            return costs[cost] = ((int)Math.Min(int.MaxValue, total), matches.ToArray());
        }

        internal int Count(UpgradeResourceCost cost) => Match(cost).Total;

        // Each normal catalog entry asks for distinct materials. Its purchase button
        // only needs the cached counts, without building a flow graph or an item list.
        internal bool CanSupply(IEnumerable<UpgradeResourceCost> requirements)
        {
            if (!CheckCounts(requirements, out bool overlaps)) return false;
            return !overlaps || TryPlan(requirements, out _, out _);
        }

        private bool CheckCounts(IEnumerable<UpgradeResourceCost> requirements, out bool overlaps)
        {
            overlaps = false;
            var seen = new HashSet<int>();
            foreach (var demand in requirements)
            {
                if (demand.Amount <= 0) continue;
                var match = Match(demand);
                if (match.Total < demand.Amount) return false;
                foreach (int index in match.Matches)
                    if (!seen.Add(index)) overlaps = true;
            }
            return true;
        }

        internal bool TryPlan(IEnumerable<UpgradeResourceCost> requirements,
            out List<Item> usePhysical, out Dictionary<Identifier, int> useWarehouse)
        {
            usePhysical = new();
            useWarehouse = new();
            var demands = requirements.Where(c => c.Amount > 0).ToArray();
            if (demands.Length == 0) return true;
            if (!CheckCounts(demands, out bool overlaps)) return false;
            if (!overlaps)
            {
                foreach (var demand in demands)
                {
                    int remaining = demand.Amount;
                    var matches = Match(demand).Matches;
                    foreach (int index in matches)
                    {
                        var items = goods[index].Physical;
                        int take = Math.Min(remaining, items.Count);
                        usePhysical.AddRange(items.Take(take));
                        remaining -= take;
                        if (remaining == 0) break;
                    }
                    if (remaining == 0) continue;
                    foreach (int index in matches)
                    {
                        var entry = goods[index];
                        int take = Math.Min(remaining, entry.Stored);
                        if (take == 0) continue;
                        useWarehouse.Add(entry.Prefab.Identifier, take);
                        remaining -= take;
                        if (remaining == 0) break;
                    }
                }
                return true;
            }

            // A tag and a specific item can compete for the same piece. Source -> cost ->
            // matching prefab -> sink allows a previous choice to move to another prefab.
            int firstPrefab = 1 + demands.Length;
            int sink = firstPrefab + goods.Count;
            var flow = new Allocation(sink);
            var supplies = new Dictionary<int, Edge>();
            long needed = 0;
            for (int i = 0; i < demands.Length; i++)
            {
                var demand = demands[i];
                needed += demand.Amount;
                flow.Connect(0, i + 1, demand.Amount);
                foreach (int index in Match(demand).Matches)
                {
                    int node = firstPrefab + index;
                    flow.Connect(i + 1, node, demand.Amount);
                    if (!supplies.ContainsKey(index))
                        supplies.Add(index, flow.Connect(node, sink, goods[index].Physical.Count));
                }
            }

            // Exhaust physical supply first. Adding warehouse capacity lets later paths
            // reassign which cost uses a prefab while retaining the physical units already used.
            long missing = needed - flow.Assign(needed);
            if (missing > 0)
            {
                foreach (var (index, edge) in supplies) edge.Remaining += goods[index].Stored;
                if (flow.Assign(missing) != missing) return false;
            }
            foreach (var (index, edge) in supplies)
            {
                var entry = goods[index];
                long used = edge.Reverse.Remaining;
                int physical = (int)Math.Min(entry.Physical.Count, used);
                usePhysical.AddRange(entry.Physical.Take(physical));
                if (used > physical) useWarehouse.Add(entry.Prefab.Identifier, (int)(used - physical));
            }
            return true;
        }

        private sealed class Edge
        {
            internal readonly int To;
            internal long Remaining;
            internal Edge Reverse;
            internal Edge(int to, long remaining) => (To, Remaining) = (to, remaining);
        }

        private sealed class Allocation
        {
            private readonly List<Edge>[] edges;
            private readonly int[] visited;
            private readonly int sink;
            private int search;
            internal Allocation(int sink)
            {
                this.sink = sink;
                edges = new List<Edge>[sink + 1];
                visited = new int[sink + 1];
            }

            internal Edge Connect(int from, int to, long capacity)
            {
                var edge = new Edge(to, capacity);
                var reverse = new Edge(from, 0) { Reverse = edge };
                edge.Reverse = reverse;
                (edges[from] ??= new()).Add(edge);
                (edges[to] ??= new()).Add(reverse);
                return edge;
            }

            internal long Assign(long amount)
            {
                long assigned = 0;
                while (assigned < amount)
                {
                    search++;
                    long sent = Push(0, amount - assigned);
                    if (sent == 0) break;
                    assigned += sent;
                }
                return assigned;
            }

            private long Push(int node, long amount)
            {
                if (node == sink) return amount;
                visited[node] = search;
                foreach (var edge in edges[node])
                {
                    if (edge.Remaining == 0 || visited[edge.To] == search) continue;
                    long sent = Push(edge.To, Math.Min(edge.Remaining, amount));
                    if (sent == 0) continue;
                    edge.Remaining -= sent;
                    edge.Reverse.Remaining += sent;
                    return sent;
                }
                return 0;
            }
        }
    }
}
