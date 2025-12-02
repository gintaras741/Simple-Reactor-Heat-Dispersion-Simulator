using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using Serilog;
using Serilog.Core;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Diagnostics;
namespace ReactorHeatSimulator;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private bool _isRunning;
    private CancellationTokenSource _cts;
    private WriteableBitmap _bitmap;

    private double[,] _gridA;
    private double[,] _gridB;
    private int _size;
    private int _threads;

    const byte MAT_COOLANT = 0;
    const byte MAT_FUEL = 1;
    const byte MAT_CONTROL = 2;

    const double ALPHA = 0.20;

    const double DECAY_COOLANT = 0.999;
    const double DECAY_FUEL = 0.999;
    const double DECAY_CONTROL = 0.1;

    private byte[,] _materialGrid;

    private const double CONVERGENCE_TOLERANCE = 10.0;
    private long _totalIterations = 0;
    private double _maxFluxChange = double.MaxValue;

    // Benchmarking fields
    private Stopwatch _benchmarkStopwatch = new();
    private long _frameCount = 0;
    private double _lastFps = 0;
    private double _avgIterationTimeMs = 0;
    private long _totalSimulationTimeMs = 0;

    public MainWindow()
    {
        InitializeComponent();
        Log.Information("MainWindow initialized");
    }

    private async void btnToggle_Click(object sender, RoutedEventArgs e)
    {
        
        if (_isRunning)
        {
            _cts.Cancel();
            _isRunning = false;
            btnToggle.Content = "START";
            btnToggle.Background = new SolidColorBrush(Color.FromRgb(0, 122, 204));

            return;
        }

        if (!int.TryParse(txtSize.Text, out _size)) _size = 500;
        _threads = (int)sliderThreads.Value;

        _isRunning = true;
        btnToggle.Content = "STOP";
        btnToggle.Background = new SolidColorBrush(Color.FromRgb(200, 50, 50));

        InitializeSimulation(_size);

        _cts = new CancellationTokenSource();

        try {
            await Task.Run(() => SimulationLoop(_cts.Token), _cts.Token);
        }
        catch (OperationCanceledException) {
            Log.Information("Simulation loop canceled");
        }
    }

    private void InitializeSimulation(int size) {
        _gridA = new double[size, size];
        _gridB = new double[size, size];
        _materialGrid = new byte[size, size];

        _bitmap = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
        reactorImage.Source = _bitmap;

        int rodRadius = size / 30;
        if (rodRadius < 2) rodRadius = 2;

        int spacing = size / 10;
        int margin  = size / 10;

        // Place rods in checkerboard pattern
        for (int cy = margin; cy <= size - margin; cy += spacing) {
            for (int cx = margin; cx <= size - margin; cx += spacing) {
                int colIndex = cx / spacing;
                int rowIndex = cy / spacing;

                bool isControlRod = (colIndex + rowIndex) % 2 == 1;

                if (!isControlRod) {
                    PlaceBlock(cx, cy, size, rodRadius, MAT_CONTROL);
                } else {
                    PlaceBlock(cx, cy, size, rodRadius, MAT_FUEL);
                }
            }
        }
    }

    private void PlaceBlock(int centerX, int centerY, int gridSize, int radius, byte materialType) {
        int startY = Math.Max(0, centerY - radius);
        int endY = Math.Min(gridSize - 1, centerY + radius);
        int startX = Math.Max(0, centerX - radius);
        int endX = Math.Min(gridSize - 1, centerX + radius);

        double radiusSquared = radius * radius;

        for (int y = startY; y <= endY; y++) {
            for (int x = startX; x <= endX; x++) {
                double dx = x - centerX;
                double dy = y - centerY;
                if (dx * dx + dy * dy <= radiusSquared) {
                    _materialGrid[y, x] = materialType;
                }
            }
        }
    }

    private void SimulationLoop(CancellationToken token)
    {
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = _threads, CancellationToken = token };

        int stepsPerRender = 20;

        int width = _size;
        int height = _size;

        _totalIterations = 0;
        _maxFluxChange = double.MaxValue;
        _frameCount = 0;
        _totalSimulationTimeMs = 0;

        var totalStopwatch = Stopwatch.StartNew();
        var frameStopwatch = new Stopwatch();

        while (!token.IsCancellationRequested && _maxFluxChange > CONVERGENCE_TOLERANCE) {
            frameStopwatch.Restart();

            for (int k = 0; k < stepsPerRender; k++) {
                for (int i = 0; i < width; i++) {
                    _gridB[0, i] = 0;
                    _gridB[height - 1, i] = 0;
                    _gridB[i, 0] = 0;
                    _gridB[i, width - 1] = 0;
                }

                Parallel.For(1, height - 1, parallelOptions, y => {
                    for (int x = 1; x < width -1; x++) {
                        
                        byte mat = _materialGrid[y, x];
                        double decay = DECAY_COOLANT;
                        double generation = 0.0;

                        if (mat == MAT_FUEL) {
                            decay = DECAY_FUEL;
                            generation = 300.0;
                        } else if (mat == MAT_CONTROL) {
                            decay = DECAY_CONTROL;
                        }

                        double incomingFlux = (_gridA[y - 1, x] + _gridA[y + 1, x] + 
                                _gridA[y, x - 1] + _gridA[y, x + 1]);
                        
                        double diffusionResult = ((1.0 - 4.0 * ALPHA) * _gridA[y, x] + (ALPHA * incomingFlux));
                        
                        double newTemp = decay * (diffusionResult + generation);
                        _gridB[y, x] = Math.Max(0, newTemp);
                    }
                });

                _totalIterations++;
            }
            
            // Check convergence ONCE per frame
            double sumAbsoluteChange = 0;
            long cellCount = (long) _size * _size;

            for (int y = 0; y < _size; y++) {
                for (int x = 0; x < _size; x++) {
                    sumAbsoluteChange += Math.Abs(_gridB[y, x] - _gridA[y, x]);
                }
            }
            _maxFluxChange = sumAbsoluteChange / cellCount;
            
            // Swap ONCE per frame
            var temp = _gridA;
            _gridA = _gridB;
            _gridB = temp;

            frameStopwatch.Stop();
            _frameCount++;
            _totalSimulationTimeMs = totalStopwatch.ElapsedMilliseconds;
            
            // Calculate metrics
            double frameTimeMs = frameStopwatch.Elapsed.TotalMilliseconds;
            _avgIterationTimeMs = _totalSimulationTimeMs / (double)(_totalIterations > 0 ? _totalIterations : 1);
            _lastFps = _frameCount / (totalStopwatch.Elapsed.TotalSeconds > 0 ? totalStopwatch.Elapsed.TotalSeconds : 1);
            double iterationsPerSecond = _totalIterations / (totalStopwatch.Elapsed.TotalSeconds > 0 ? totalStopwatch.Elapsed.TotalSeconds : 1);

            Application.Current.Dispatcher.Invoke(() => {
                UpdateHeatMap();
                lblStatus.Text = $"Grid: {_size}x{_size} | Threads: {_threads}\n" +
                                 $"Iterations: {_totalIterations:N0} | Iter/sec: {iterationsPerSecond:N0}\n" +
                                 $"Avg Change: {_maxFluxChange:F2} (target: {CONVERGENCE_TOLERANCE})\n" +
                                 $"Total time: {_totalSimulationTimeMs / 1000.0:F1}s";
            });
        }

        totalStopwatch.Stop();
        Log.Information("Simulation completed: {Iterations} iterations in {Time}ms ({IterPerSec} iter/sec)",
            _totalIterations, _totalSimulationTimeMs, _totalIterations * 1000.0 / (_totalSimulationTimeMs > 0 ? _totalSimulationTimeMs : 1));
    }

    private unsafe void UpdateHeatMap() {
        _bitmap.Lock();

        IntPtr backBuffer = _bitmap.BackBuffer;
        int stride = _bitmap.BackBufferStride;

        double maxFluxForColoring = 20000.0;

            byte* ptr = (byte*)backBuffer;

            for (int y = 0; y < _size; y++)
            {
                for (int x = 0; x < _size; x++)
                {
                    double flux = _gridA[y, x];

                    // Normalize flux to a 0.0 - 1.0 range
                    double normalizedFlux = flux / maxFluxForColoring;
                    if (normalizedFlux < 0.0) normalizedFlux = 0.0;
                    if (normalizedFlux > 1.0) normalizedFlux = 1.0;

                    // --- Color Interpolation Logic ---
                    // This creates a gradient from Dark Blue -> Magenta -> Red
                    byte r = 0, g = 0, b = 0;

                    if (normalizedFlux < 0.5) // Blue to Magenta
                    {
                        // Interpolate between DarkBlue (0,0,139) and Magenta (255,0,255)
                        double factor = normalizedFlux * 2;
                        b = (byte)(128 + 127 * factor);
                        r = (byte)(0 + 255 * factor);
                    }
                    else // Magenta to Red
                    {
                        // Interpolate between Magenta (255,0,255) and Red (255,0,0)
                        double factor = (normalizedFlux - 0.5) * 2;
                        r = 255;
                        b = (byte)(255 - 255 * factor);
                    }
                    
                    // To avoid black, ensure a minimum blue value for very cold areas
                    if (b < 60 && r < 60 && g < 60)
                    {
                        b = 60;
                    }


                    // Calculate memory address for pixel (y, x)
                    // Each pixel is 4 bytes (B, G, R, Alpha) in Bgr32 format
                    int offset = y * stride + x * 4;

                    // Set colors (BGR32 format)
                    ptr[offset + 0] = b; // Blue channel
                    ptr[offset + 1] = g; // Green channel
                    ptr[offset + 2] = r; // Red channel
                    ptr[offset + 3] = 255; // Alpha channel
                }
            }

        _bitmap.AddDirtyRect(new Int32Rect(0, 0, _size, _size));
        _bitmap.Unlock();
    }


}

