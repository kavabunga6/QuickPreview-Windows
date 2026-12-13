using System.IO;
using Microsoft.Web.WebView2.Core;

internal static class StlImportChecks
{
    internal static async Task CheckAsync(string fixtures, CoreWebView2 core, Func<string, Task> prepare,
        Action<bool, string> check)
    {
        var triangle = Path.Combine(fixtures, "triangle.stl");
        var square = Path.Combine(fixtures, "square.stl");
        const string first = "facet normal 0 0 1\nouter loop\nvertex 0 0 0\nvertex 1 0 0\nvertex 1 1 0\nendloop\nendfacet\n";
        const string second = "facet normal 0 0 1\nouter loop\nvertex 1 1 0\nvertex 0 1 0\nvertex 0 0 0\nendloop\nendfacet\n";
        File.WriteAllText(triangle, "solid a\n" + first + "endsolid a\n");
        File.WriteAllText(square, "solid b\n" + first + second + "endsolid b\n");

        // Detect the cause of the one-second pauses even on a fast or unthrottled machine.
        // Observe scheduling only during import. Leave callback order and delays unchanged.
        var probe = await core.AddScriptToExecuteOnDocumentCreatedAsync(@"(() => {
          if (location.origin !== 'https://quickpreview-model.invalid' || location.pathname !== '/viewer.html') return;
          const original = window.setTimeout;
          window.shortImportTimers = 0;
          window.setTimeout = function (callback, delay = 0, ...args) {
            if (!window.quickPreviewModel && delay <= 10) window.shortImportTimers++;
            return original.call(window, callback, delay, ...args);
          };
          window.restoreTimerProbe = () => { window.setTimeout = original; };
        })()");
        try
        {
            async Task Verify(int expected, string scenario)
            {
                var timers = await core.ExecuteScriptAsync("window.shortImportTimers");
                check(timers == "0", $"{scenario} short import timers: {timers}");
                // Force one frame since requestAnimationFrame pauses in a hidden WebView.
                var result = await core.ExecuteScriptAsync(@"(() => {
                  const q = window.quickPreviewModel, n = q.viewer.GetViewer();
                  OV.Viewer.prototype.ResizeRenderer.call(n, 480, 300);
                  const sphere = n.GetBoundingSphere(() => true);
                  n.FitSphereToWindow(sphere, false);
                  n.AdjustClippingPlanesToSphere(sphere);
                  OV.Viewer.prototype.Render.call(n);
                  const gl = n.renderer.getContext();
                  gl.finish();
                  return !gl.isContextLost() && n.renderer.info.render.triangles > 0 ? q.triangles : null;
                })()");
                check(result == expected.ToString(), $"{scenario} expected {expected} rendered STL triangles, got {result}");
            }

            await prepare(triangle);
            await Verify(1, "First STL");
            await prepare(square);
            await Verify(2, "Different STL");
            await prepare(square);
            await Verify(2, "Repeated STL");
            var earlier = prepare(triangle);
            await Task.Delay(18);
            var middle = prepare(square);
            await Task.Delay(12);
            await Task.WhenAll(earlier, middle, prepare(triangle));
            await Verify(1, "Rapid STL changes");
        }
        finally
        {
            core.RemoveScriptToExecuteOnDocumentCreated(probe);
            await core.ExecuteScriptAsync("window.restoreTimerProbe?.()");
        }
    }
}
