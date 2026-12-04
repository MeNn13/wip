using System;
using System.IO;
using System.Text;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;

[ScriptedImporter(2, "earthgrid")]
public sealed class EarthGridImporter : ScriptedImporter
{
    private const double EquatorialRadiusMetres = 6378137.0;
    private const double Flattening = 1.0 / 298.257223563;
    private const double EccentricitySquared = Flattening * (2.0 - Flattening);

    [SerializeField, Range(16, 1440)]
    private int longitudeSegments = 1440;

    [SerializeField, Range(0f, 100f)]
    [Tooltip("Scale terrain heights measured from sea level. Use 1 for true relief.")]
    private float reliefExaggeration = 12f;

    [SerializeField, Tooltip("Use negative elevations to show the ocean floor.")]
    private bool includeOceanFloor = false;

    public override void OnImportAsset(AssetImportContext context)
    {
        try
        {
            using var reader = new BinaryReader(File.OpenRead(context.assetPath));
            if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "ERT1")
                throw new InvalidDataException("Expected the ERT1 Earth grid header.");

            Grid terrain = Grid.Read(reader);
            Grid geoid = Grid.Read(reader);
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Unexpected data after the geoid grid.");

            int columns = Mathf.Clamp(longitudeSegments, 16, 1440);
            Mesh mesh = CreateMesh(terrain, geoid, columns, "Earth");
            Mesh overview = CreateMesh(terrain, geoid, Mathf.Max(16, columns / 4), "Earth Overview");
            context.AddObjectToAsset("EarthOverview", overview);
            context.AddObjectToAsset("EarthMesh", mesh);
            context.SetMainObject(mesh);
        }
        catch (Exception error) when (error is IOException || error is InvalidDataException)
        {
            context.LogImportError($"Could not import {context.assetPath}: {error.Message}");
        }
    }

    private Mesh CreateMesh(Grid terrain, Grid geoid, int columns, string meshName)
    {
        int rows = columns / 2;
        int stride = columns + 1;
        float exaggeration = Mathf.Clamp(reliefExaggeration, 0f, 100f);
        var positions = new Vector3[(rows + 1) * stride];
        var normals = new Vector3[positions.Length];
        var uv = new Vector2[positions.Length];
        var indices = new int[6 * columns * (rows - 1)];
        var sinLongitude = new double[stride];
        var cosLongitude = new double[stride];

        for (int x = 0; x < columns; x++)
        {
            double longitude = 2 * Math.PI * x / columns - Math.PI;
            sinLongitude[x] = Math.Sin(longitude);
            cosLongitude[x] = Math.Cos(longitude);
        }
        sinLongitude[columns] = sinLongitude[0];
        cosLongitude[columns] = cosLongitude[0];

        for (int y = 0; y <= rows; y++)
        {
            double vFromNorth = (double)y / rows;
            double latitude = Math.PI * (0.5 - vFromNorth);
            double sinLatitude = Math.Sin(latitude);
            bool atPole = y == 0 || y == rows;
            double cosLatitude = atPole ? 0.0 : Math.Cos(latitude);
            // Prime vertical radius of curvature, in units of the WGS84 equatorial radius.
            double n = 1.0 / Math.Sqrt(1.0 - EccentricitySquared * sinLatitude * sinLatitude);

            for (int x = 0; x <= columns; x++)
            {
                double u = (double)x / columns;
                double sampleU = atPole || x == columns ? 0.0 : u;
                double height = atPole ? terrain.Sample(0.0, vFromNorth)
                                       : terrain.SampleFootprint(sampleU, vFromNorth, columns, rows);
                if (!includeOceanFloor)
                    height = Math.Max(0.0, height);
                double undulationMetres = geoid.Sample(sampleU, vFromNorth) * 0.01;
                double offset = (undulationMetres + height * exaggeration) / EquatorialRadiusMetres;
                double parallelRadius = (n + offset) * cosLatitude;
                int index = y * stride + x;
                positions[index] = new Vector3(
                    (float)(parallelRadius * sinLongitude[x]),
                    (float)((n * (1.0 - EccentricitySquared) + offset) * sinLatitude),
                    (float)(-parallelRadius * cosLongitude[x]));
                uv[index] = new Vector2((float)u, (float)(1.0 - vFromNorth));
            }
        }

        // Central differences cross the date line, so its two UV vertices share one normal.
        for (int y = 0; y <= rows; y++)
        {
            int row = y * stride;
            for (int x = 0; x < columns; x++)
            {
                int i = row + x;
                if (y == 0 || y == rows)
                {
                    normals[i] = y == 0 ? Vector3.up : Vector3.down;
                }
                else
                {
                    int westIndex = row + (x + columns - 1) % columns;
                    int eastIndex = row + (x + 1) % columns;
                    Vector3 east = (positions[eastIndex] - positions[westIndex]).normalized;
                    Vector3 south = positions[i + stride] - positions[i - stride];
                    normals[i] = Vector3.Cross(east, south).normalized;
                }
            }
            normals[row + columns] = normals[row];
        }

        int nextIndex = 0;
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++)
            {
                int a = y * stride + x;
                int b = a + stride;
                if (y != 0)
                {
                    indices[nextIndex++] = a;
                    indices[nextIndex++] = a + 1;
                    indices[nextIndex++] = b;
                }
                if (y != rows - 1)
                {
                    indices[nextIndex++] = a + 1;
                    indices[nextIndex++] = b + 1;
                    indices[nextIndex++] = b;
                }
            }
        }

        var mesh = new Mesh
        {
            name = meshName,
            indexFormat = positions.Length > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16,
            vertices = positions,
            normals = normals,
            uv = uv,
            triangles = indices
        };
        return mesh;
    }

    private sealed class Grid
    {
        private readonly int width;
        private readonly int height;
        private readonly short[] samples;

        private Grid(int width, int height, short[] samples)
        {
            this.width = width;
            this.height = height;
            this.samples = samples;
        }

        public static Grid Read(BinaryReader reader)
        {
            int width = reader.ReadInt32();
            int height = reader.ReadInt32();
            long count = (long)width * height;
            if (width < 2 || height < 2 || count > int.MaxValue)
                throw new InvalidDataException($"Invalid grid dimensions {width} × {height}.");
            if (count * sizeof(short) > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException($"Incomplete {width} × {height} grid.");

            var samples = new short[(int)count];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = reader.ReadInt16();
            return new Grid(width, height, samples);
        }

        // Tent filter over a mesh cell. The wider footprint of the overview grid
        // suppresses terrain frequencies that its triangles cannot represent.
        public double SampleFootprint(double u, double v, int columns, int rows)
        {
            double halfU = 0.5 / columns;
            double halfV = 0.5 / rows;
            double west = u - halfU;
            double east = u + halfU;
            if (west < 0.0) west += 1.0;
            if (east >= 1.0) east -= 1.0;
            double north = Math.Max(0.0, v - halfV);
            double south = Math.Min(1.0, v + halfV);

            double northBand = Sample(west, north) + 2 * Sample(u, north) + Sample(east, north);
            double middleBand = Sample(west, v) + 2 * Sample(u, v) + Sample(east, v);
            double southBand = Sample(west, south) + 2 * Sample(u, south) + Sample(east, south);
            return (northBand + 2 * middleBand + southBand) / 16.0;
        }

        public double Sample(double u, double vFromNorth)
        {
            double x = u * width;
            double y = vFromNorth * (height - 1);
            int x0 = (int)x;
            int x1 = (x0 + 1) % width;
            int row0 = (int)y;
            int row1 = Math.Min(row0 + 1, height - 1);
            double fx = x - x0;
            double fy = y - row0;
            double north = (1 - fx) * samples[row0 * width + x0] + fx * samples[row0 * width + x1];
            double south = (1 - fx) * samples[row1 * width + x0] + fx * samples[row1 * width + x1];
            return (1 - fy) * north + fy * south;
        }
    }
}
