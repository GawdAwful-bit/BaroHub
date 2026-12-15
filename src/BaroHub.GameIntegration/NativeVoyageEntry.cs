using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Common;
using Microsoft.Xna.Framework;

namespace BaroHub.GameIntegration;

public static class NativeVoyageEntry
{
    private const float Clearance = 300f;

    public static Vector2? FindClearSpawn(Level level, Vector2 dimensions, bool fromStart)
    {
        var entry = fromStart ? level.StartPosition : level.EndPosition;
        var exit = fromStart ? level.EndPosition : level.StartPosition;
        float towardRoute = Math.Sign(exit.X - entry.X);
        float xStep = dimensions.X * 0.6f + Clearance;
        float yStep = dimensions.Y * 0.6f + Clearance;
        Vector2 half = dimensions * 0.5f + new Vector2(Clearance);
        foreach (float forward in new[] { 0f, 1f, 2f })
        {
            foreach (float depth in new[] { 0f, -1f, 1f, -2f })
            {
                var candidate = entry + new Vector2(towardRoute * forward * xStep, depth * yStep);
                if (IsClear(level, candidate, half)) { return candidate; }
            }
        }
        // Vanilla entry coordinates can lie above a dock or behind the terrain
        // enclosing it. Try the nearby main-tunnel waypoints on this side.
        float radius = Math.Min(level.Size.X * 0.25f, Math.Max(24_000f, dimensions.X * 6f));
        foreach (var candidate in level.PathPoints.Where(point => point.TunnelType == Level.TunnelType.MainPath &&
                     Vector2.DistanceSquared(entry, point.Position) <= radius * radius)
                     .OrderBy(point => Vector2.DistanceSquared(entry, point.Position)).Select(point => point.Position))
        {
            if (IsClear(level, candidate, half)) { return candidate; }
        }
        return null;
    }

    public static bool IsClear(Level level, Vector2 position, Vector2 halfSize)
    {
        var min = position - halfSize;
        var max = position + halfSize;
        if (min.X < 0 || max.X > level.Size.X || max.Y > level.Size.Y || min.Y <= Level.MaxEntityDepth) { return false; }
        if (Submarine.Loaded.Any(sub =>
        {
            var rect = sub.Borders;
            var at = sub.WorldPosition;
            return min.X <= at.X + rect.Right && max.X >= at.X + rect.Left &&
                min.Y <= at.Y + rect.Y && max.Y >= at.Y + rect.Y - rect.Height;
        })) { return false; }
        if (Character.CharacterList.Any(body => !body.Removed && body.Submarine is null &&
            body.WorldPosition.X >= min.X && body.WorldPosition.X <= max.X &&
            body.WorldPosition.Y >= min.Y && body.WorldPosition.Y <= max.Y)) { return false; }
        if (level.IsPositionInsideWall(position)) { return false; }

        bool clear = true;
        var area = new AABB(ConvertUnits.ToSimUnits(min), ConvertUnits.ToSimUnits(max));
        Vector2 simHalf = ConvertUnits.ToSimUnits(halfSize);
        var shape = new PolygonShape(PolygonTools.CreateRectangle(simHalf.X, simHalf.Y), 1f);
        var placement = new Transform(ConvertUnits.ToSimUnits(position), 0f);
        GameMain.World.QueryAABB(fixture =>
        {
            if (fixture.IsSensor || (fixture.CollisionCategories & (Physics.CollisionLevel | Physics.CollisionWall)) == 0)
            {
                return true;
            }
            fixture.Body.GetTransform(out Transform transform);
            for (int child = 0; child < fixture.Shape.ChildCount; child++)
            {
                if (!Collision.TestOverlap(shape, 0, fixture.Shape, child, ref placement, ref transform)) { continue; }
                clear = false;
                return false;
            }
            return true;
        }, ref area);
        return clear;
    }
}
