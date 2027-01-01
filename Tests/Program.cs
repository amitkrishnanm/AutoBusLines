using System;
using AutoBusLines;

internal static class Program
{
    private static int _passed;

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("Assertion failed: " + message);
        _passed++;
    }

    private static void TestMinHeap()
    {
        var heap = new MinHeap<string>();
        heap.Enqueue("d", 12.5f);
        heap.Enqueue("a", -3.0f);
        heap.Enqueue("c", 5.0f);
        heap.Enqueue("b", 0.0f);
        heap.Enqueue("c2", 5.0f);

        Assert(heap.Count == 5, "MinHeap count after 5 enqueues");
        Assert(heap.Dequeue() == "a", "MinHeap pops smallest priority (-3)");
        Assert(heap.Dequeue() == "b", "MinHeap pops 0");
        string third = heap.Dequeue();
        string fourth = heap.Dequeue();
        Assert((third == "c" && fourth == "c2") || (third == "c2" && fourth == "c"), "MinHeap pops equal priorities");
        Assert(heap.Dequeue() == "d", "MinHeap pops largest priority (12.5)");
        Assert(heap.Count == 0, "MinHeap empty after 5 dequeues");

        var intHeap = new MinHeap<int>();
        var rng = new Random(42);
        for (int i = 0; i < 500; i++)
        {
            int v = rng.Next(-1000, 1000);
            intHeap.Enqueue(v, v);
        }

        int prev = int.MinValue;
        while (intHeap.Count > 0)
        {
            int cur = intHeap.Dequeue();
            Assert(cur >= prev, "MinHeap maintains non-decreasing order over 500 random items");
            prev = cur;
        }
    }

    private static void TestDataModels()
    {
        var route = new PlannedRoute();
        Assert(route.Enabled && route.Stops != null && route.Stops.Count == 0, "PlannedRoute defaults");

        var stop = new PlannedStopData();
        Assert(stop.Enabled, "PlannedStopData enabled by default");

        var summary = new NetworkHealthSummary();
        Assert(summary.Diagnostics != null && summary.PrimaryWarning == "", "NetworkHealthSummary defaults");

        Assert(Setting.DiscoveredStopPrefabNames.Count == 7, "Setting default stop prefab list has 7 vanilla models");
        Assert(Setting.TicketPriceGameDefault == 8 && Setting.TicketPriceMin == 0, "Setting default ticket bounds");
    }

    public static int Main()
    {
        TestMinHeap();
        TestDataModels();
        Console.WriteLine($"AutoBusLines.Tests passed ({_passed} assertions).");
        return 0;
    }
}
