using System;
using System.Reflection;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

internal readonly record struct PlacementFootprint(int Left, int Top, int Width, int Height)
{
    internal int Right => Left + Width;
    internal int Bottom => Top + Height;

    internal static bool TryCreate(BuildPlacementIntent placement, out PlacementFootprint footprint)
    {
        footprint = default;
        var width = (int)MathF.Round(placement.SizeX);
        var height = (int)MathF.Round(placement.SizeY);
        const float quarterTurn = MathF.PI / 2;
        var rotation = (int)MathF.Round(placement.Rotation / quarterTurn);
        if (width <= 0 || height <= 0 || width * height > 1024 ||
            placement.SizeX != width || placement.SizeY != height ||
            Math.Abs(rotation) > 4 || MathF.Abs(placement.Rotation - rotation * quarterTurn) > 0.00001f)
            return false;

        if (rotation % 2 != 0) (width, height) = (height, width);
        var left = placement.PositionX - width * 0.5f;
        var top = placement.PositionY - height * 0.5f;
        // Maps.AddConstruction rounds the lower edge down and the upper edge up.
        // A rectangle on a half-unit boundary can cover an extra grid cell.
        if (left * 2 != MathF.Round(left * 2) || top * 2 != MathF.Round(top * 2))
            return false;
        var firstX = (int)MathF.Floor(left);
        var firstY = (int)MathF.Floor(top);
        footprint = new PlacementFootprint(firstX, firstY,
            (int)MathF.Ceiling(left + width) - firstX, (int)MathF.Ceiling(top + height) - firstY);
        return true;
    }
}

internal sealed class PlacementRules
{
    internal const string BlockedTerrain = "That blueprint cannot be placed on the host's terrain.";
    private const int DefaultBlockedTerrain = 0xDEE;
    private readonly Type _float2;
    private readonly Type _int2;
    private readonly PropertyInfo _bounds;
    private readonly MethodInfo _withinBounds;
    private readonly PropertyInfo _entityManager;
    private readonly MethodInfo _completeJobs;
    private readonly MethodInfo _getConstruction;
    private readonly FieldInfo _constructionType;
    private readonly FieldInfo _constructionKey;
    private readonly FieldInfo _category;
    private readonly PropertyInfo _terrain;
    private readonly PropertyInfo _terrainCreated;
    private readonly PropertyInfo _terrainAt;
    private readonly MethodInfo _terrainContains;
    private readonly PropertyInfo _mapTileSize;
    private readonly PropertyInfo _allowedTerrain;
    private readonly PropertyInfo _blockedTerrain;

    internal PlacementRules(Assembly game, Type world, Type float2, Type placeableData)
    {
        _float2 = float2;
        _int2 = float2.Assembly.GetType("Unity.Mathematics.int2", throwOnError: true)!;
        var instance = OutlandersGameApi.Instance;
        var @static = OutlandersGameApi.Static;
        _bounds = OutlandersGameApi.RequireProperty(world, "worldBounds", instance);
        _withinBounds = OutlandersGameApi.RequireMethod(_bounds.PropertyType, "WithinBounds", instance, _float2);
        _entityManager = OutlandersGameApi.RequireProperty(world, "EntityManager", instance);
        _completeJobs = OutlandersGameApi.RequireMethod(_entityManager.PropertyType, "CompleteAllTrackedJobs", instance);
        var maps = OutlandersGameApi.RequireType(game, "Maps");
        _getConstruction = OutlandersGameApi.RequireMethod(maps, "GetConstruction", @static, _float2);
        _constructionType = _getConstruction.ReturnType.GetField("ConstructionType", instance)!;
        _constructionKey = _getConstruction.ReturnType.GetField("Key", instance)!;
        _category = _constructionKey.FieldType.GetField("Category", instance)!;
        var terrainSystem = OutlandersGameApi.RequireType(game, "TerrainSystem");
        _terrain = OutlandersGameApi.RequireProperty(terrainSystem, "Terrain", @static);
        _terrainCreated = OutlandersGameApi.RequireProperty(_terrain.PropertyType, "IsCreated", instance);
        _terrainContains = OutlandersGameApi.RequireMethod(_terrain.PropertyType, "PositionInsideBounds", instance, _int2);
        _terrainAt = _terrain.PropertyType.GetProperty("Item", instance, null, typeof(int), new[] { _int2 }, null)
            ?? throw new MissingMemberException(_terrain.PropertyType.FullName, "Item(int2)");
        _mapTileSize = OutlandersGameApi.RequireProperty(OutlandersGameApi.RequireType(game, "TilesUtil"), "TileMultiple", @static);
        _allowedTerrain = OutlandersGameApi.RequireProperty(placeableData, "BuildTerrain", instance);
        _blockedTerrain = OutlandersGameApi.RequireProperty(placeableData, "BlockBuildTerrain", instance);
    }

    internal bool IsInsideWorld(object world, PlacementFootprint footprint)
    {
        var bounds = _bounds.GetValue(world);
        return _withinBounds.Invoke(bounds, new[] { Point(footprint.Left, footprint.Top) }) is true &&
            _withinBounds.Invoke(bounds, new[] { Point(footprint.Right - 1, footprint.Bottom - 1) }) is true;
    }

    internal bool IsInsideWorld(object world, float x, float y) =>
        _withinBounds.Invoke(_bounds.GetValue(world), new[] { Point(x, y) }) is true;

    internal readonly record struct TerrainCheck(object Grid, int BlockedMask, int TileSize);

    internal TerrainCheck PrepareTerrainCheck(object world, object definition)
    {
        _completeJobs.Invoke(_entityManager.GetValue(world), null);
        var terrain = _terrain.GetValue(null);
        if (terrain == null || _terrainCreated.GetValue(terrain) is not true)
            throw new InvalidOperationException("The host terrain is not ready.");

        // BuildingMapSystem builds the invalid mask from the selected prefab.
        // The terrain grid itself is independent of the host's current tool.
        var mask = ((int)_blockedTerrain.GetValue(definition)! | DefaultBlockedTerrain) &
            ~(int)_allowedTerrain.GetValue(definition)!;
        var tileSize = (int)_mapTileSize.GetValue(null)!;
        if (tileSize <= 0)
            throw new InvalidOperationException("The host tile size is unavailable.");
        return new TerrainCheck(terrain, mask, tileSize);
    }

    internal bool IsTerrainAllowed(TerrainCheck terrain, PlacementFootprint footprint)
    {
        var left = RoundDown(footprint.Left, terrain.TileSize);
        var top = RoundDown(footprint.Top, terrain.TileSize);
        var right = RoundDown(footprint.Right - 1, terrain.TileSize) + terrain.TileSize;
        var bottom = RoundDown(footprint.Bottom - 1, terrain.TileSize) + terrain.TileSize;
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            var cell = Activator.CreateInstance(_int2, x, y);
            if (_terrainContains.Invoke(terrain.Grid, new[] { cell }) is not true ||
                ((int)_terrainAt.GetValue(terrain.Grid, new[] { cell })! & terrain.BlockedMask) != 0)
                return false;
        }
        return true;
    }

    private static int RoundDown(int value, int multiple) => value - ((value % multiple) + multiple) % multiple;

    internal bool IsOccupied(PlacementFootprint footprint)
    {
        for (var y = footprint.Top; y < footprint.Bottom; y++)
        for (var x = footprint.Left; x < footprint.Right; x++)
        {
            var entry = _getConstruction.Invoke(null, new[] { Point(x, y) })!;
            if (Convert.ToInt32(_constructionType.GetValue(entry)) == 3 ||
                Convert.ToInt32(_category.GetValue(_constructionKey.GetValue(entry))) is 3 or 4 or 9 or 10)
                return true;
        }
        return false;
    }

    private object Point(float x, float y) => Activator.CreateInstance(_float2, x, y)!;
}
