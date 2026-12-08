// Copied from AlphaDefect UiCallStubber.cs (IlScan only).
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Runs;
using System.Reflection;
namespace Sts2Headless;
public static class IlScan
{
    public static IEnumerable<MethodBase> Callees(byte[] il, Module module, MethodBase owner)
    {
        Type[]? typeArgs = owner.DeclaringType?.IsGenericType == true ? owner.DeclaringType.GetGenericArguments() : null;
        Type[]? methodArgs = owner is MethodInfo { IsGenericMethod: true } mi ? mi.GetGenericArguments() : null;
        for (int i = 0; i + 4 < il.Length; i++)
        {
            byte op = il[i];
            bool isCall = op == 0x28 || op == 0x6F || op == 0x73;           // call / callvirt / newobj
            bool isFtn = op == 0xFE && i + 5 < il.Length && il[i + 1] == 0x06; // ldftn
            if (!isCall && !isFtn) continue;
            int token = BitConverter.ToInt32(il, isFtn ? i + 2 : i + 1);
            if ((token >> 24) is not (0x06 or 0x0A or 0x2B)) continue;      // MethodDef / MemberRef / MethodSpec
            MethodBase? m = null;
            try { m = module.ResolveMethod(token, typeArgs, methodArgs); } catch { }
            if (m != null) yield return m;
        }
    }
}

// Copied from AlphaDefect RunSession.cs
public static class RunSessionMap {
    public static IEnumerable<MapPoint> Travelable(RunState s)
    {
        var map = s.Map;
        if (s.VisitedMapCoords.Count == 0) return new[] { map.StartingMapPoint };
        MapCoord last = s.VisitedMapCoords[^1];
        if (map.SecondBossMapPoint != null && last == map.BossMapPoint.coord) return new[] { map.SecondBossMapPoint };
        if (last.row == map.GetRowCount() - 1) return new[] { map.BossMapPoint };
        var point = map.GetPoint(last);
        return point == null ? new[] { map.StartingMapPoint } : MapTravel.GetTravelablePointsFrom(s, point);
    }
}
