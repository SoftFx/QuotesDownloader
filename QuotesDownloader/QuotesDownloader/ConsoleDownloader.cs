using NDesk.Options;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using SoftFX.Net.Core;
using TickTrader.FDK.Client;
using TickTrader.FDK.Common;

namespace QuotesDownloader
{
    /// <summary>
    /// Command line mode. Designed to be called from scripts (R, Python, bat):
    /// writes to the caller's stdout (pipe or parent console), never waits for a key
    /// unless --pause is given, and returns a non-zero exit code on any failure.
    /// </summary>
    public static class ConsoleDownloader
    {
        const int STD_OUTPUT_HANDLE = -11;
        const int STD_ERROR_HANDLE = -12;
        const int ATTACH_PARENT_PROCESS = -1;
        const uint FILE_TYPE_UNKNOWN = 0;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AllocConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AttachConsole(int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool FreeConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll")]
        static extern uint GetFileType(IntPtr hFile);

        delegate bool SignalHandler(int consoleSignal);

        [DllImport("Kernel32", EntryPoint = "SetConsoleCtrlHandler")]
        static extern bool SetSignalHandler(SignalHandler handler, bool add);

        // keep a reference so the GC does not collect the native callback
        static SignalHandler signalHandler;

        static bool HasRedirectedHandle(int std)
        {
            var h = GetStdHandle(std);
            return h != IntPtr.Zero && h != new IntPtr(-1) && GetFileType(h) != FILE_TYPE_UNKNOWN;
        }

        /// <summary>Binds Console to the caller. Returns true when a new console window was created.</summary>
        static bool SetupConsole()
        {
            if (HasRedirectedHandle(STD_OUTPUT_HANDLE))
            {
                // stdout is a pipe/file (R system2, Python subprocess, "> file"): use it as is
                var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                Console.SetOut(stdout);
                if (HasRedirectedHandle(STD_ERROR_HANDLE))
                    Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
                else
                    Console.SetError(stdout);
                return false;
            }

            bool created = false;
            if (!AttachConsole(ATTACH_PARENT_PROCESS))
                created = AllocConsole();

            var conout = new StreamWriter(new FileStream("CONOUT$", FileMode.Open, FileAccess.Write)) { AutoFlush = true };
            Console.SetOut(conout);
            Console.SetError(conout);
            if (!created)
                Console.WriteLine();
            return created;
        }

        public static int ConsoleMain(string[] args)
        {
            bool newWindow = SetupConsole();
            bool pause = newWindow;
            int exitCode = 0;

            try
            {
                bool pauseFlag;
                exitCode = Run(args, out pauseFlag);
                pause = pause || pauseFlag;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Error : " + ex.Message);
                exitCode = 1;
            }

            if (pause)
            {
                Console.WriteLine("Press Enter to exit...");
                Console.ReadLine();
            }
            Console.Out.Flush();
            FreeConsole();
            return exitCode;
        }

        static DateTime ParseUtc(string v)
        {
            return DateTime.SpecifyKind(DateTime.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), DateTimeKind.Utc);
        }

        static int Run(string[] args, out bool pause)
        {
            pause = false;
            bool pauseOpt = false;
            bool help = false;

            string address = "ttlive.fxopen.com";
            string login = "100";
            string password = "TTqfdeppmhDR";
            int port = 5042;

            var to = DateTime.UtcNow.Date.AddDays(-7);
            var from = to.AddDays(-7);
            string symbol = "EURUSD";
            string periodicity = "H1";
            PriceType priceType = PriceType.Bid;
            bool bars = false;
            bool level2 = false;
            bool vwap = false;
            bool verbose = false;
            int threads = 4;
            string outputType = "csv";
            string location = null;

            var options = new OptionSet()
            {
                { "a|address=", "server address", v => address = v },
                { "u|username=", "login", v => login = v },
                { "w|password=", "password", v => password = v },
                { "p|port=", "QuoteStore port (default 5042)", v => port = int.Parse(v) },
                { "h|?|help", "show this help", v => help = v != null },
                { "t|dateto=", "end date, UTC", v => to = ParseUtc(v) },
                { "f|datefrom=", "start date, UTC", v => from = ParseUtc(v) },
                { "s|symbol=", "symbol(s), several separated by '|' or ','", v => symbol = v },
                { "d|periodicity=", "bar period: S1,S10,M1,M5,M15,M30,H1,H4,D1,W1,MN1", v => periodicity = v },
                { "o|output=", "csv | hdf5 | csv_zip", v => outputType = v },
                { "l|location=", "output folder", v => location = v },
                { "v|verbose=", "true/false", v => verbose = bool.Parse(v) },
                { "j|threads=", "symbols downloaded in parallel (default 4)", v => threads = Math.Max(1, int.Parse(v)) },
                { "pause", "wait for Enter before exit", v => pauseOpt = v != null },
                { "r|request=", "Bids | Asks | Ticks | Level2 | VWAP", v =>
                    {
                        switch (v.ToLowerInvariant())
                        {
                            case "bids": priceType = PriceType.Bid; bars = true; break;
                            case "asks": priceType = PriceType.Ask; bars = true; break;
                            case "ticks": break;
                            case "level2": level2 = true; break;
                            case "vwap": vwap = true; break;
                            default: throw new OptionException("Unknown request type: " + v, "request");
                        }
                    }
                },
            };

            try
            {
                options.Parse(args);
            }
            catch (OptionException e)
            {
                Console.Error.WriteLine(e.Message);
                Console.Error.WriteLine("Try `QuotesDownloader --help' for more information.");
                return 2;
            }
            pause = pauseOpt;

            if (help)
            {
                Console.WriteLine("QuotesDownloader usage:");
                options.WriteOptionDescriptions(Console.Out);
                return 0;
            }

            if (string.IsNullOrEmpty(location))
            {
                location = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Quotes", DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
            }
            Directory.CreateDirectory(location);

            var symbols = ParseSymbols(symbol);
            var client = new QuoteStore("QuotesDownloader", port: port, validateClientCertificate: (object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors sslPolicyErrors) => true);
            try
            {
                client.Connect(address, -1);
                client.Login(login, password, "", "", "", -1);
                if (verbose)
                    Console.WriteLine($"Connected to {address}:{port}. Downloading {symbols.Count} symbol(s)...");

                int failed = 0;
                var cancel = new CancellationTokenSource();
                var active = new List<Downloader>();
                signalHandler = signal =>
                {
                    cancel.Cancel();
                    lock (active)
                        foreach (var d in active) d.CancelDownload();
                    return true;
                };
                SetSignalHandler(signalHandler, true);

                var po = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancel.Token };
                try
                {
                    Parallel.ForEach(symbols, po, s =>
                    {
                        var started = DateTime.UtcNow;
                        Downloader downloader = bars
                            ? new Downloader(client, outputType, location, s, from, to, priceType, new BarPeriod(periodicity))
                            : new Downloader(client, outputType, location, s, from, to, level2, vwap);

                        bool ok = true;
                        downloader.Message += (o, e) =>
                        {
                            // Downloader reports failures through Message (exception text)
                            if (e.Value.Contains("Exception") || e.Value.StartsWith("Error"))
                                ok = false;
                            if (verbose || !ok)
                                Console.WriteLine($"{s}: {e.Value}");
                        };
                        lock (active) active.Add(downloader);
                        downloader.Start();
                        downloader.Wait();
                        lock (active) active.Remove(downloader);

                        if (ok)
                            Console.WriteLine($"OK {s} ({(DateTime.UtcNow - started).TotalSeconds:0.0}s)");
                        else
                        {
                            Console.WriteLine($"FAILED {s}");
                            Interlocked.Increment(ref failed);
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    Console.Error.WriteLine("Cancelled.");
                    return 3;
                }

                if (verbose)
                    Console.WriteLine(failed == 0 ? "Downloading finished successfully." : $"Finished with {failed} failed symbol(s).");
                return failed == 0 ? 0 : 1;
            }
            finally
            {
                try { client.Disconnect(Reason.ClientRequest("QuotesDownloader")); } catch { }
                client.Dispose();
            }
        }

        static List<string> ParseSymbols(string symbols)
        {
            return (symbols ?? "").Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();
        }
    }
}
