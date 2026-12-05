using System.Windows.Controls;
using System.Windows.Input;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Styles;
using Mapsui.Tiling;
using NetTopologySuite.Geometries;

namespace Telemetry.Client;

public partial class WorldMap : UserControl
{
    private readonly MemoryLayer pathLayer = new() { Name = "Path" };
    private readonly MemoryLayer markerLayer = new() { Name = "Car" };
    private readonly MemoryLayer linesLayer = new() { Name = "Lines", Style = null };
    private readonly MemoryLayer markersLayer = new() { Name = "Markers", Style = null };
    private (double x, double y)[] points = [];

    public event Action<int>? Hovered;

    public WorldMap()
    {
        InitializeComponent();
        MapView.Map.Layers.Add(OpenStreetMap.CreateTileLayer("TelemetryClient"));
        pathLayer.Style = new VectorStyle { Line = new Pen(Color.Red, 3) };
        MapView.Map.Layers.Add(linesLayer);
        MapView.Map.Layers.Add(pathLayer);
        MapView.Map.Layers.Add(markersLayer);
        markerLayer.Style = new SymbolStyle { SymbolScale = 0.6, Fill = new Brush(Color.Red) };
        MapView.Map.Layers.Add(markerLayer);
        MapView.MouseMove += OnMouseMove;
    }

    public void Show(double[] lat, double[] lon, bool zoom = true)
    {
        points = lat.Zip(lon)
            .Select(p => SphericalMercator.FromLonLat(p.Second, p.First))
            .ToArray();
        var coords = points.Select(p => new Coordinate(p.x, p.y)).ToArray();

        pathLayer.Features = coords.Length > 1
            ? [new GeometryFeature { Geometry = new LineString(coords) }]
            : [];

        pathLayer.DataHasChanged();
        if (zoom && pathLayer.Extent is not null)
            MapView.Map.Navigator.ZoomToBox(pathLayer.Extent.Grow(50));

        MapView.Refresh();
    }

    public void ShowLines(IEnumerable<(double[] Lat, double[] Lon, byte R, byte G, byte B, double Width)> lines, bool zoom = true)
    {
        var features = new List<IFeature>();
        foreach (var line in lines)
        {
            var coords = line.Lat.Zip(line.Lon)
                .Select(p => SphericalMercator.FromLonLat(p.Second, p.First))
                .Select(p => new Coordinate(p.x, p.y))
                .ToArray();
            if (coords.Length < 2)
                continue;

            var feature = new GeometryFeature { Geometry = new LineString(coords) };
            feature.Styles.Add(new VectorStyle { Line = new Pen(new Color(line.R, line.G, line.B), line.Width) });
            features.Add(feature);
        }

        linesLayer.Features = features;
        linesLayer.DataHasChanged();
        if (zoom && linesLayer.Extent is not null)
            MapView.Map.Navigator.ZoomToBox(linesLayer.Extent.Grow(50));
        MapView.Refresh();
    }

    public void ShowMarkers(IEnumerable<(double Lat, double Lon, byte R, byte G, byte B)> markers)
    {
        var features = new List<IFeature>();
        foreach (var m in markers)
        {
            var (x, y) = SphericalMercator.FromLonLat(m.Lon, m.Lat);
            var feature = new PointFeature(x, y);
            feature.Styles.Add(new SymbolStyle { SymbolScale = 0.5, Fill = new Brush(new Color(m.R, m.G, m.B)) });
            features.Add(feature);
        }

        markersLayer.Features = features;
        markersLayer.DataHasChanged();
        MapView.Refresh();
    }

    public void ZoomTo(double latMin, double lonMin, double latMax, double lonMax)
    {
        var (x1, y1) = SphericalMercator.FromLonLat(lonMin, latMin);
        var (x2, y2) = SphericalMercator.FromLonLat(lonMax, latMax);
        MapView.Map.Navigator.ZoomToBox(new MRect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2)));
        MapView.Refresh();
    }

    public void ShowPosition(double lat, double lon, bool follow = true)
    {
        var (x, y) = SphericalMercator.FromLonLat(lon, lat);
        markerLayer.Features = [new PointFeature(x, y)];
        markerLayer.DataHasChanged();
        if (follow)
            MapView.Map.Navigator.CenterOn(x, y);
        MapView.Refresh();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (points.Length == 0)
            return;

        var pos = e.GetPosition(MapView);
        var view = MapView.Map.Navigator.Viewport;
        var worldX = view.CenterX + (pos.X - view.Width / 2) * view.Resolution;
        var worldY = view.CenterY - (pos.Y - view.Height / 2) * view.Resolution;

        var best = 0;
        var bestDist = double.MaxValue;
        for (var k = 0; k < points.Length; k++)
        {
            var dx = points[k].x - worldX;
            var dy = points[k].y - worldY;
            var d = dx * dx + dy * dy;
            if (d < bestDist)
            {
                bestDist = d;
                best = k;
            }
        }

        Hovered?.Invoke(best);
    }
}
