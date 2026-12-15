using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-5 / CR-05 / AC-25: when cluster stock is short, it is allotted by order priority,
// then order creation time (earliest first), then OrderId and OrderItemId, giving each demand
// Math.Min(demand.Quantity, remaining). Negative inputs throw ArgumentOutOfRangeException.
// Reflection is used so this file compiles before ClusterShortageAllotter exists. The test
// fails until the allotter is added.
public class ClusterShortageAllotterTests
{
    private const string AllotterTypeName = "ClusterShortageAllotter";

    [Fact]
    public void Allot_ShortStock_AllotsByPriorityThenOrderDateEarliestFirst()
    {
        var day0 = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        var demands = new[]
        {
            new DemandSpec(priority: 2, orderDate: day0.AddDays(1), orderId: 1, orderItemId: 11, quantity: 50),
            new DemandSpec(priority: 1, orderDate: day0.AddDays(2), orderId: 2, orderItemId: 21, quantity: 50),
            new DemandSpec(priority: 1, orderDate: day0.AddDays(1), orderId: 3, orderItemId: 31, quantity: 40),
            new DemandSpec(priority: 3, orderDate: day0, orderId: 4, orderItemId: 41, quantity: 60),
        };

        // 200 required, 80 available (AC-25)
        var allotted = InvokeAllot(80, demands);

        Assert.Equal(40m, Get(allotted, 31)); // priority 1, earliest
        Assert.Equal(40m, Get(allotted, 21)); // priority 1, later -> remaining 40
        Assert.Equal(0m, Get(allotted, 11));  // priority 2 -> nothing left
        Assert.Equal(0m, Get(allotted, 41));  // priority 3, despite earliest date
        Assert.Equal(80m, allotted.Values.Sum());
    }

    [Fact]
    public void Allot_EnoughStock_AllotsFullDemandQuantities()
    {
        var day0 = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        var demands = new[]
        {
            new DemandSpec(1, day0, 1, 11, 50),
            new DemandSpec(1, day0.AddHours(1), 2, 21, 60),
            new DemandSpec(2, day0, 3, 31, 40),
        };

        var allotted = InvokeAllot(150, demands);

        Assert.Equal(50m, Get(allotted, 11));
        Assert.Equal(60m, Get(allotted, 21));
        Assert.Equal(40m, Get(allotted, 31));
    }

    [Fact]
    public void Allot_NegativeAvailableQty_ThrowsArgumentOutOfRange()
    {
        var demands = new[] { new DemandSpec(1, DateTime.UtcNow, 1, 11, 10) };
        var ex = CaptureInvocationException(() => InvokeAllot(-1, demands));
        Assert.IsAssignableFrom<ArgumentOutOfRangeException>(ex);
    }

    [Fact]
    public void Allot_NegativeDemandQuantity_ThrowsArgumentOutOfRange()
    {
        var demands = new[] { new DemandSpec(1, DateTime.UtcNow, 1, 11, -5) };
        var ex = CaptureInvocationException(() => InvokeAllot(10, demands));
        Assert.IsAssignableFrom<ArgumentOutOfRangeException>(ex);
    }

    // ------------------------------------------- typed: AC-25 shortfalls, tie-breaks, boundaries

    private const long Sku = 7;
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AC25_200Required80Available_ReportsShortfallForEveryUnmetDemand()
    {
        // Required 50 + 60 + 40 + 50 = 200, available 80.
        var result = ClusterShortageAllotter.Allot(80m, new[]
        {
            NewDemand(order: 1, priority: 4, Day.AddHours(1), 50m),
            NewDemand(order: 2, priority: 2, Day.AddHours(3), 60m),
            NewDemand(order: 3, priority: 4, Day, 40m),
            NewDemand(order: 4, priority: 5, Day, 50m)
        });

        // Priority 2 first (60), then priority 4 earliest created (order 3 gets the last 20), the rest get nothing.
        Assert.Equal(new long[] { 2, 3, 1, 4 }, result.Allotments.Select(a => a.OrderId));
        Assert.Equal(new[] { 60m, 20m, 0m, 0m }, result.Allotments.Select(a => a.AllottedQuantity));
        Assert.Equal(new long[] { 3, 1, 4 }, result.Shortfalls.Select(s => s.OrderId));
        Assert.Equal(new[] { 20m, 50m, 50m }, result.Shortfalls.Select(s => s.ShortQuantity));
        Assert.Equal(120m, result.Shortfalls.Sum(s => s.ShortQuantity));
    }

    [Fact]
    public void Allot_SamePriorityAndOrderDate_TieBrokenByOrderIdThenOrderItemId()
    {
        var ordered = ClusterShortageAllotter.OrderForAllotment(new[]
        {
            NewDemand(order: 9, priority: 1, Day, 1m, item: 1),
            NewDemand(order: 3, priority: 1, Day, 1m, item: 8),
            NewDemand(order: 3, priority: 1, Day, 1m, item: 2)
        });

        Assert.Equal(new[] { (3L, 2L), (3L, 8L), (9L, 1L) }, ordered.Select(d => (d.OrderId, d.OrderItemId)));
    }

    [Fact]
    public void Allot_InputOrderDoesNotChangeTheResult()
    {
        var demands = new[]
        {
            NewDemand(order: 1, priority: 4, Day, 30m),
            NewDemand(order: 2, priority: 1, Day, 30m),
            NewDemand(order: 3, priority: 2, Day, 30m)
        };

        var forward = ClusterShortageAllotter.Allot(45m, demands);
        var reversed = ClusterShortageAllotter.Allot(45m, Enumerable.Reverse(demands));

        Assert.Equal(forward.Allotments, reversed.Allotments);
        Assert.Equal(forward.Shortfalls, reversed.Shortfalls);
    }

    [Fact]
    public void Allot_ResultEnumeratesItsAllotmentsInAllotmentOrder()
    {
        var result = ClusterShortageAllotter.Allot(5m, new[]
        {
            NewDemand(order: 1, priority: 2, Day, 5m),
            NewDemand(order: 2, priority: 1, Day, 5m)
        });

        Assert.Equal(result.Allotments, result.ToList());
        Assert.Equal(2L, result.First().OrderId);
    }

    [Fact]
    public void Allot_ZeroAvailable_EveryDemandIsShortInFull()
    {
        var result = ClusterShortageAllotter.Allot(0m, new[]
        {
            NewDemand(order: 1, priority: 1, Day, 5m),
            NewDemand(order: 2, priority: 2, Day, 7m)
        });

        Assert.All(result.Allotments, a => Assert.Equal(0m, a.AllottedQuantity));
        Assert.Equal(new[] { 5m, 7m }, result.Shortfalls.Select(s => s.ShortQuantity));
    }

    [Fact]
    public void Allot_AvailableExactlyEqualsDemand_NoShortfall()
    {
        var result = ClusterShortageAllotter.Allot(12m, new[]
        {
            NewDemand(order: 1, priority: 1, Day, 5m),
            NewDemand(order: 2, priority: 2, Day, 7m)
        });

        Assert.Equal(new[] { 5m, 7m }, result.Allotments.Select(a => a.AllottedQuantity));
        Assert.Empty(result.Shortfalls);
    }

    [Fact]
    public void Allot_NoDemands_ReturnsEmptyResult()
    {
        var result = ClusterShortageAllotter.Allot(100m, Array.Empty<RouteOrderDemand>());

        Assert.Empty(result.Allotments);
        Assert.Empty(result.Shortfalls);
    }

    [Fact]
    public void Allot_ZeroQuantityDemand_IsAllottedZeroAndNotShort()
    {
        var result = ClusterShortageAllotter.Allot(0m, new[] { NewDemand(order: 1, priority: 1, Day, 0m) });

        Assert.Equal(0m, Assert.Single(result.Allotments).AllottedQuantity);
        Assert.Empty(result.Shortfalls);
    }

    [Fact]
    public void Allot_DemandsForDifferentSkus_ThrowsArgumentException()
    {
        var demands = new[]
        {
            NewDemand(order: 1, priority: 1, Day, 1m),
            new RouteOrderDemand(2, 20, Sku + 1, 1, Day, 1m)
        };

        Assert.Throws<ArgumentException>(() => ClusterShortageAllotter.Allot(10m, demands));
    }

    [Fact]
    public void Allot_NullDemands_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => ClusterShortageAllotter.Allot(10m, null!));
    }

    // ------------------------------------------- typed: Distribute backs allotments with real stock rows

    [Fact]
    public void Distribute_SplitsAllotmentsAcrossPoolSegmentsInOrder()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", 50m), ("row-B", 30m) };
        var allotments = new[]
        {
            new ClusterAllotment(2, 20, Sku, 60m),
            new ClusterAllotment(3, 30, Sku, 20m)
        };

        var parts = ClusterShortageAllotter.Distribute(pool, allotments);

        Assert.Equal(
            new[] { (2L, "row-A", 50m), (2L, "row-B", 10m), (3L, "row-B", 20m) },
            parts.Select(p => (p.Allotment.OrderId, p.Segment, p.Quantity)));
    }

    [Fact]
    public void Distribute_SkipsZeroAllotmentsAndEmptySegments()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("empty", 0m), ("row-B", 5m) };
        var allotments = new[]
        {
            new ClusterAllotment(1, 10, Sku, 0m),
            new ClusterAllotment(2, 20, Sku, 5m)
        };

        var part = Assert.Single(ClusterShortageAllotter.Distribute(pool, allotments));

        Assert.Equal((2L, "row-B", 5m), (part.Allotment.OrderId, part.Segment, part.Quantity));
    }

    [Fact]
    public void Distribute_AllotmentsLargerThanPool_ThrowsArgumentException()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", 5m) };

        Assert.Throws<ArgumentException>(
            () => ClusterShortageAllotter.Distribute(pool, new[] { new ClusterAllotment(1, 10, Sku, 6m) }));
    }

    [Fact]
    public void Distribute_NegativeSegment_ThrowsArgumentOutOfRange()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", -1m) };

        Assert.Throws<ArgumentOutOfRangeException>(
            () => ClusterShortageAllotter.Distribute(pool, Array.Empty<ClusterAllotment>()));
    }

    private static RouteOrderDemand NewDemand(long order, int priority, DateTime createdAt, decimal qty, long? item = null) =>
        new(order, item ?? order * 10, Sku, priority, createdAt, qty);

    // ---------------------------------------------------------------- helpers

    private sealed class DemandSpec
    {
        public DemandSpec(int priority, DateTime orderDate, int orderId, int orderItemId, int quantity)
        {
            Priority = priority;
            OrderDate = orderDate;
            OrderId = orderId;
            OrderItemId = orderItemId;
            Quantity = quantity;
        }

        public int Priority { get; }
        public DateTime OrderDate { get; }
        public int OrderId { get; }
        public int OrderItemId { get; }
        public int Quantity { get; }

        public object? ValueFor(string name)
        {
            switch (name.ToLowerInvariant())
            {
                case "priority": return Priority;
                case "orderdate": return OrderDate;
                case "orderid": return OrderId;
                case "orderitemid": return OrderItemId;
                case "quantity": return Quantity;
                default: return null;
            }
        }
    }

    private static decimal Get(Dictionary<string, decimal> map, int orderItemId)
        => map.TryGetValue(orderItemId.ToString(), out var v) ? v : 0m;

    private static Exception CaptureInvocationException(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            var inner = ex;
            while (inner is TargetInvocationException tie && tie.InnerException != null)
            {
                inner = tie.InnerException;
            }
            return inner;
        }
        throw new Xunit.Sdk.XunitException("Expected ArgumentOutOfRangeException but no exception was thrown.");
    }

    private static Type FindAllotterType()
    {
        var candidates = new List<Assembly>();
        try { candidates.Add(Assembly.Load(new AssemblyName("Wms.PickList.Application"))); } catch { }
        candidates.AddRange(AppDomain.CurrentDomain.GetAssemblies());
        var baseDir = AppContext.BaseDirectory;
        var appDll = Path.Combine(baseDir, "Wms.PickList.Application.dll");
        if (File.Exists(appDll))
        {
            try { candidates.Add(Assembly.LoadFrom(appDll)); } catch { }
        }

        foreach (var asm in candidates.Distinct())
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException rtle) { types = rtle.Types.Where(t => t != null).ToArray()!; }
            catch { continue; }

            var match = types.FirstOrDefault(t => t.Name == AllotterTypeName);
            if (match != null) return match;
        }

        Assert.Fail($"Type '{AllotterTypeName}' was not found in Wms.PickList.Application " +
                    "(expected Services/Generation/ClusterShortageAllotter.cs for DEMO-5 CR-05).");
        throw new InvalidOperationException();
    }

    private static Dictionary<string, decimal> InvokeAllot(int availableQty, IReadOnlyList<DemandSpec> specs)
    {
        var allotterType = FindAllotterType();
        var method = allotterType
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
            .Where(m => m.Name == "Allot")
            .OrderBy(m => m.GetParameters().Length)
            .FirstOrDefault(m => m.GetParameters().Any(p => GetElementType(p.ParameterType) != null)
                                 && m.GetParameters().Any(p => IsNumeric(p.ParameterType)));
        Assert.True(method != null, $"{AllotterTypeName}.Allot(availableQty, demands) was not found.");

        var parameters = method!.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            var elementType = GetElementType(p.ParameterType);
            if (elementType != null)
            {
                args[i] = BuildCollection(p.ParameterType, elementType, specs);
            }
            else if (IsNumeric(p.ParameterType))
            {
                args[i] = ConvertTo(availableQty, p.ParameterType);
            }
            else
            {
                args[i] = p.HasDefaultValue ? p.DefaultValue : DefaultOf(p.ParameterType);
            }
        }

        object? target = null;
        if (!method.IsStatic)
        {
            target = Activator.CreateInstance(allotterType, nonPublic: true);
        }

        var result = method.Invoke(target, args);
        return ReadResult(result, specs);
    }

    private static Dictionary<string, decimal> ReadResult(object? result, IReadOnlyList<DemandSpec> specs)
    {
        var map = new Dictionary<string, decimal>();
        Assert.NotNull(result);

        if (result is IDictionary dict)
        {
            foreach (DictionaryEntry entry in dict)
            {
                var key = ExtractOrderItemId(entry.Key) ?? entry.Key?.ToString() ?? string.Empty;
                map[key] = Convert.ToDecimal(entry.Value);
            }
            return map;
        }

        if (result is IEnumerable enumerable)
        {
            var items = enumerable.Cast<object?>().ToList();
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                if (item == null) continue;

                if (IsNumeric(item.GetType()))
                {
                    // Parallel to sorted order is ambiguous; assume parallel to input order.
                    map[specs[index].OrderItemId.ToString()] = Convert.ToDecimal(item);
                    continue;
                }

                var id = ExtractOrderItemId(item);
                Assert.True(id != null, $"Could not read OrderItemId from allotment result item of type {item.GetType().Name}.");
                var qty = ExtractAllottedQuantity(item);
                Assert.True(qty != null, $"Could not read allotted quantity from result item of type {item.GetType().Name}.");
                map[id!] = map.TryGetValue(id!, out var existing) ? existing + qty!.Value : qty!.Value;
            }
            return map;
        }

        Assert.Fail($"Unsupported Allot result type {result!.GetType().Name}.");
        return map;
    }

    private static string? ExtractOrderItemId(object? obj)
    {
        if (obj == null) return null;
        var type = obj.GetType();
        if (IsNumeric(type) || type == typeof(string)) return obj.ToString();

        var direct = type.GetProperty("OrderItemId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (direct != null) return direct.GetValue(obj)?.ToString();

        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.GetIndexParameters().Length > 0) continue;
            var pt = prop.PropertyType;
            if (pt.IsPrimitive || pt == typeof(string) || pt == typeof(decimal) || pt == typeof(DateTime)) continue;
            var nested = prop.GetValue(obj);
            if (nested == null) continue;
            var nestedProp = nested.GetType().GetProperty("OrderItemId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (nestedProp != null) return nestedProp.GetValue(nested)?.ToString();
        }
        return null;
    }

    private static decimal? ExtractAllottedQuantity(object obj)
    {
        var props = obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && IsNumeric(p.PropertyType))
            .ToList();

        var allot = props.FirstOrDefault(p => p.Name.IndexOf("Allot", StringComparison.OrdinalIgnoreCase) >= 0)
                    ?? props.FirstOrDefault(p => p.Name.IndexOf("Allocated", StringComparison.OrdinalIgnoreCase) >= 0)
                    ?? props.FirstOrDefault(p => p.Name.Equals("Quantity", StringComparison.OrdinalIgnoreCase))
                    ?? props.FirstOrDefault(p => p.Name.EndsWith("Qty", StringComparison.OrdinalIgnoreCase));
        if (allot == null) return null;
        var value = allot.GetValue(obj);
        return value == null ? 0m : Convert.ToDecimal(value);
    }

    private static object BuildCollection(Type collectionType, Type elementType, IReadOnlyList<DemandSpec> specs)
    {
        var demands = specs.Select(s => CreateDemand(elementType, s)).ToList();
        if (collectionType.IsArray)
        {
            var array = Array.CreateInstance(elementType, demands.Count);
            for (var i = 0; i < demands.Count; i++) array.SetValue(demands[i], i);
            return array;
        }

        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType))!;
        foreach (var d in demands) list.Add(d);
        return list;
    }

    private static object CreateDemand(Type demandType, DemandSpec spec)
    {
        object instance;
        var parameterless = demandType.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        if (parameterless != null || demandType.IsValueType)
        {
            instance = Activator.CreateInstance(demandType, nonPublic: true)!;
        }
        else
        {
            var ctor = demandType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .OrderByDescending(c => c.GetParameters().Length)
                .First();
            var ctorArgs = ctor.GetParameters()
                .Select(p =>
                {
                    var v = spec.ValueFor(p.Name ?? string.Empty);
                    return v != null ? ConvertTo(v, p.ParameterType)
                        : p.HasDefaultValue ? p.DefaultValue : DefaultOf(p.ParameterType);
                })
                .ToArray();
            instance = ctor.Invoke(ctorArgs);
        }

        foreach (var name in new[] { "Priority", "OrderDate", "OrderId", "OrderItemId", "Quantity" })
        {
            var prop = demandType.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop != null && prop.CanWrite)
            {
                prop.SetValue(instance, ConvertTo(spec.ValueFor(name)!, prop.PropertyType));
                continue;
            }
            var field = demandType.GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (field != null && !field.IsInitOnly)
            {
                field.SetValue(instance, ConvertTo(spec.ValueFor(name)!, field.FieldType));
            }
        }
        return instance;
    }

    private static Type? GetElementType(Type type)
    {
        if (type == typeof(string)) return null;
        if (type.IsArray) return type.GetElementType();
        var enumerableInterface = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            ? type
            : type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
        var element = enumerableInterface?.GetGenericArguments()[0];
        if (element == null || IsNumeric(element) || element == typeof(object)) return null;
        return element;
    }

    private static bool IsNumeric(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        return t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(decimal)
               || t == typeof(double) || t == typeof(float) || t == typeof(uint) || t == typeof(ulong);
    }

    private static object? DefaultOf(Type type) => type.IsValueType ? Activator.CreateInstance(type) : null;

    private static object? ConvertTo(object value, Type targetType)
    {
        var t = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (t.IsInstanceOfType(value)) return value;
        if (t == typeof(DateTimeOffset) && value is DateTime dt) return new DateTimeOffset(dt);
        if (t == typeof(DateOnly) && value is DateTime d2) return DateOnly.FromDateTime(d2);
        if (t == typeof(Guid))
        {
            var n = Convert.ToInt32(value);
            return new Guid(n, 0, 0, new byte[8]);
        }
        if (t == typeof(string)) return Convert.ToString(value);
        if (t.IsEnum) return Enum.ToObject(t, Convert.ToInt32(value));
        return Convert.ChangeType(value, t);
    }
}
