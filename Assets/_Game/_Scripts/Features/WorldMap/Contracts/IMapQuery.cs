namespace Warfront.Maps
{
    public interface IMapQuery
    {
        EarthMapSample Sample(double longitude, double latitude);
        bool TryNearestBoundary(EarthMapLayer layer, double longitude, double latitude,
            double maxDistanceKm, out EarthMapBoundary result);
    }
}
