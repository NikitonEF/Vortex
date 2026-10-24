using Avalonia.Controls;

namespace Vortex.App.Views;

public partial class MainWindow : Window
{
    private const string Html = """
    <!DOCTYPE html>
    <html><head><meta charset="utf-8">
    <script src="https://unpkg.com/force-graph"></script>
    <style>body{margin:0;overflow:hidden;background:#0d1117}</style></head>
    <body><div id="graph"></div>
    <script>
      const N = 50;
      const data = {
        nodes: [...Array(N).keys()].map(i => ({ id: i })),
        links: [...Array(N).keys()].filter(i => i > 0)
          .map(i => ({ source: i, target: Math.floor(Math.random() * i) }))
      };
      ForceGraph()(document.getElementById('graph'))
        .graphData(data)
        .nodeColor(() => '#58a6ff')
        .linkColor(() => '#30363d')
        .onNodeClick(n => {
          if (typeof invokeCSharpAction === 'function') invokeCSharpAction(String(n.id));
        });
    </script></body></html>
    """;

    public MainWindow()
    {
        InitializeComponent();

        Web.WebMessageReceived += (_, e) =>
            System.Diagnostics.Debug.WriteLine($"[spike] клик по узлу: {e.Body}");

        Web.NavigateToString(Html);
    }
}