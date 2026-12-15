using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
