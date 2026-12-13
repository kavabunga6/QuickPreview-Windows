using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

internal static class StlOrientation
{
    private const string Prefix = "off-center-tetrahedron.";
    internal static string StlPath(string fixtures) => Path.Combine(fixtures, Prefix + "STL");

    internal static async Task CheckAsync(string fixtures, CoreWebView2 browser, Func<string, Task> prepare,
        Func<Task> refresh, Action<bool, string> check)
    {
        // An asymmetric off-center model and a generated STEP cube cover both OV coordinate
        // conventions. Leave STL open for the manual orbit and F5 checks.
        var prefix = Path.Combine(fixtures, Prefix);
        WriteFixtures(prefix);
        foreach (var format in new[] { "obj", "off", "ply", "amf", "3mf", "step", "stp", "STL" })
        {
            await prepare(prefix + format);
            await CheckProjectionAsync(browser, format, check);
        }

        var before = await browser.ExecuteScriptAsync(@"(() => {
          const q = window.quickPreviewModel, n = q.viewer.GetViewer();
          document.getElementById('viewport').dispatchEvent(new Event('pointerdown'));
          const start = n.GetCamera().Clone();
          n.navigation.Orbit(25, -12);
          const moved = q.captureCamera();
          if (!moved || moved.eye.x === start.eye.x) return null;
          window.beforeStlRefresh = true;
          return moved;
        })()");
        check(before.Length > 10, "STL orbit changes the camera");
        await refresh();
        var after = await browser.ExecuteScriptAsync(@"!window.beforeStlRefresh &&
            window.quickPreviewModel.viewer.GetViewer().camera.isOrthographicCamera &&
            window.quickPreviewModel.captureCamera()");
        check(before == after, $"F5 restores manual STL orbit. Before {before} after {after}");
    }

    private static void WriteFixtures(string prefix)
    {
        (int X, int Y, int Z)[] vertices = { (-7, 1, 2), (12, 1, 2), (-7, 12, 2), (-7, 1, 9) };
        (int A, int B, int C)[] faces = { (0, 2, 1), (0, 1, 3), (0, 3, 2), (1, 2, 3) };
        var step = Path.Combine(AppContext.BaseDirectory, "cube.step");
        File.Copy(step, prefix + "step");
        File.Copy(step, prefix + "stp");
        var positions = vertices.Select(v => $"{v.X} {v.Y} {v.Z}").ToArray();
        using (var file = File.CreateText(prefix + "STL"))
        {
            file.WriteLine("solid tetrahedron");
            foreach (var (a, b, c) in faces)
            {
                file.WriteLine("facet normal 0 0 0\nouter loop");
                file.WriteLine($"vertex {positions[a]}\nvertex {positions[b]}\nvertex {positions[c]}");
                file.WriteLine("endloop\nendfacet");
            }
            file.WriteLine("endsolid tetrahedron");
        }

        File.WriteAllLines(prefix + "obj", positions.Select(p => "v " + p)
            .Concat(faces.Select(f => $"f {f.A + 1} {f.B + 1} {f.C + 1}")));
        var polygons = positions.Concat(faces.Select(f => $"3 {f.A} {f.B} {f.C}"));
        File.WriteAllLines(prefix + "off", polygons.Prepend("OFF\n4 4 6"));
        File.WriteAllLines(prefix + "ply", polygons.Prepend("ply\nformat ascii 1.0\nelement vertex 4\n" +
            "property float x\nproperty float y\nproperty float z\nelement face 4\n" +
            "property list uchar int vertex_indices\nend_header"));

        var amfVertices = string.Concat(vertices.Select(v =>
            $"<vertex><coordinates><x>{v.X}</x><y>{v.Y}</y><z>{v.Z}</z></coordinates></vertex>"));
        var amfFaces = string.Concat(faces.Select(f =>
            $"<triangle><v1>{f.A}</v1><v2>{f.B}</v2><v3>{f.C}</v3></triangle>"));
        File.WriteAllText(prefix + "amf", "<amf unit='millimeter'><object id='1'><mesh>" +
            $"<vertices>{amfVertices}</vertices><volume>{amfFaces}</volume></mesh></object></amf>");

        using var package = ZipFile.Open(prefix + "3mf", ZipArchiveMode.Create);
        void Part(string name, string body)
        {
            using var output = new StreamWriter(package.CreateEntry(name).Open());
            output.Write(body);
        }
        Part("[Content_Types].xml", "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'>" +
            "<Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/>" +
            "<Default Extension='model' ContentType='application/vnd.ms-package.3dmanufacturing-3dmodel+xml'/></Types>");
        Part("_rels/.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>" +
            "<Relationship Id='r1' Target='/3D/3dmodel.model' Type='http://schemas.microsoft.com/3dmanufacturing/2013/01/3dmodel'/></Relationships>");
        var modelVertices = string.Concat(vertices.Select(v => $"<vertex x='{v.X}' y='{v.Y}' z='{v.Z}'/>"));
        var modelFaces = string.Concat(faces.Select(f => $"<triangle v1='{f.A}' v2='{f.B}' v3='{f.C}'/>"));
        Part("3D/3dmodel.model", "<model unit='millimeter' xmlns='http://schemas.microsoft.com/3dmanufacturing/core/2015/02'>" +
            $"<resources><object id='1' type='model'><mesh><vertices>{modelVertices}</vertices><triangles>{modelFaces}</triangles>" +
            "</mesh></object></resources><build><item objectid='1'/></build></model>");
    }

    private static async Task CheckProjectionAsync(CoreWebView2 browser, string format, Action<bool, string> check)
    {
        // A hidden WebView has no reliable animation frames. Use OV's real
        // resize/render methods once per size, without activating the host.
        const string project = @"(([width, height]) => {
          const n = window.quickPreviewModel.viewer.GetViewer();
          if (!n.camera.isOrthographicCamera) return null;
          OV.Viewer.prototype.ResizeRenderer.call(n, width, height);
          const sphere = n.GetBoundingSphere(() => true);
          n.FitSphereToWindow(sphere, false);
          n.AdjustClippingPlanesToSphere(sphere);
          OV.Viewer.prototype.Render.call(n);
          const rows = [];
          n.mainModel.EnumerateMeshes(mesh => {
            const a = mesh.geometry.getAttribute('position'), p = sphere.center.clone();
            for (let i = 0; i < a.count; i++) {
              p.fromBufferAttribute(a, i).applyMatrix4(mesh.matrixWorld).project(n.camera);
              rows.push([a.getX(i), a.getY(i), a.getZ(i), p.x*n.canvas.width/2, p.y*n.canvas.height/2, p.z]);
            }
          });
          return rows;
        })";
        foreach (var size in new[] { "[480,300]", "[300,480]" })
        {
            var json = await browser.ExecuteScriptAsync(project + "(" + size + ")");
            var rows = JsonSerializer.Deserialize<float[][]>(json);
            check(rows is { Length: >= 12 } && MatchesThumbnail(rows),
                format + " vertices match Explorer3DPreview 1.2.5 orthographic orientation at " + size + ": " + json);
        }
    }

    private static bool MatchesThumbnail(float[][] rows)
    {
        // Reference basis from Explorer3DPreview v1.2.5, ThumbnailRenderer.Render.
        // Compare offsets to ignore the thumbnail's different padding and scale.
        var rotation = Matrix4x4.CreateRotationY(-0.68f) * Matrix4x4.CreateRotationX(0.52f);
        var expected = rows.Select(r => Vector3.Transform(new Vector3(r[0], r[1], r[2]), rotation)).ToArray();
        var scale = (rows.Max(r => r[3]) - rows.Min(r => r[3])) / (expected.Max(p => p.X) - expected.Min(p => p.X));
        if (!float.IsFinite(scale) || scale <= 0) return false;
        for (var i = 0; i < rows.Length; i++)
        {
            var delta = expected[i] - expected[0];
            var projected = new Vector2(rows[i][3] - rows[0][3], rows[i][4] - rows[0][4]);
            if (Vector2.Distance(projected, scale * new Vector2(delta.X, delta.Y)) > 0.01f ||
                Math.Abs(rows[i][5]) > 1 || Math.Sign(rows[0][5] - rows[i][5]) != Math.Sign(delta.Z)) return false;
        }
        return true;
    }
}
