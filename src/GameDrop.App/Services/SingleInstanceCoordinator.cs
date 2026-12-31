using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;

namespace GameDrop.App.Services
{
    /// <summary>
    /// A session-local mutex plus named pipe. The first GameDrop process owns
    /// the pipe; later processes forward their magnet URI (or an activation
    /// request) and exit. This keeps one engine and one portal in charge.
    /// </summary>
    public sealed class SingleInstanceCoordinator : IDisposable
    {
        private const string MutexName = @"Local\GameDrop.SingleInstance.EA8B3B4E735847E9";
        private const string PipeName = "GameDrop.MagnetPipe.EA8B3B4E735847E9";

        private readonly IAppLogger _logger;
        private readonly Mutex _mutex;
        private readonly bool _isPrimary;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly object _gate = new object();
        private NamedPipeServerStream _activeServer;
        private Task _serverTask;
        private bool _disposed;

        private SingleInstanceCoordinator(Mutex mutex, bool isPrimary, IAppLogger logger)
        {
            _mutex = mutex;
            _isPrimary = isPrimary;
            _logger = logger ?? NullAppLogger.Instance;
        }

        public bool IsPrimary
        {
            get { return _isPrimary; }
        }

        public static SingleInstanceCoordinator Acquire(IAppLogger logger)
        {
            bool createdNew;
            var mutex = new Mutex(true, MutexName, out createdNew);
            return new SingleInstanceCoordinator(mutex, createdNew, logger);
        }

        /// <summary>
        /// Starts the primary instance pipe listener. The handler is invoked on
        /// a worker thread; the app is responsible for marshalling to its UI.
        /// </summary>
        public void StartListening(Action<string> handler)
        {
            if (!_isPrimary || handler == null || _serverTask != null)
            {
                return;
            }

            _serverTask = Task.Run(() => ListenAsync(handler));
        }

        /// <summary>
        /// Sends one line to the primary instance, retrying briefly while its
        /// pipe listener finishes starting.
        /// </summary>
        public bool TrySend(string message, TimeSpan timeout)
        {
            if (_isPrimary || string.IsNullOrWhiteSpace(message))
            {
                return false;
            }

            var safeMessage = message
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();
            if (safeMessage.Length == 0)
            {
                return false;
            }

            var deadline = DateTime.UtcNow + timeout;
            do
            {
                try
                {
                    using (var client = new NamedPipeClientStream(
                        ".",
                        PipeName,
                        PipeDirection.Out,
                        PipeOptions.None))
                    {
                        client.Connect(250);
                        using (var writer = new StreamWriter(
                            client,
                            new UTF8Encoding(false),
                            4096,
                            true))
                        {
                            writer.WriteLine(safeMessage);
                            writer.Flush();
                        }

                        return true;
                    }
                }
                catch (TimeoutException)
                {
                    // The listener is not ready yet.
                }
                catch (UnauthorizedAccessException)
                {
                    // A pipe with a different ACL can appear during shutdown.
                }
                catch (IOException)
                {
                    // The listener may be between accept loops.
                }

                Thread.Sleep(140);
            }
            while (DateTime.UtcNow < deadline);

            return false;
        }

        private async Task ListenAsync(Action<string> handler)
        {
            while (!_cancellation.IsCancellationRequested)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    lock (_gate)
                    {
                        _activeServer = server;
                    }

                    await server
                        .WaitForConnectionAsync(_cancellation.Token)
                        .ConfigureAwait(false);

                    using (var reader = new StreamReader(
                        server,
                        new UTF8Encoding(false),
                        false,
                        4096,
                        true))
                    {
                        string line;
                        while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                        {
                            if (!string.IsNullOrWhiteSpace(line))
                            {
                                try
                                {
                                    handler(line.Trim());
                                }
                                catch (Exception exception)
                                {
                                    _logger.Warn("Downloads", "A forwarded magnet link could not be handled.", exception);
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception exception)
                {
                    if (_cancellation.IsCancellationRequested)
                    {
                        break;
                    }

                    _logger.Warn("Downloads", "The single-instance listener reported an error.", exception);
                    await Task.Delay(250).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_activeServer, server))
                        {
                            _activeServer = null;
                        }
                    }

                    if (server != null)
                    {
                        try
                        {
                            server.Dispose();
                        }
                        catch
                        {
                            // Best effort only.
                        }
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            try
            {
                _cancellation.Cancel();
            }
            catch
            {
                // Best effort only.
            }

            lock (_gate)
            {
                if (_activeServer != null)
                {
                    try
                    {
                        _activeServer.Dispose();
                    }
                    catch
                    {
                        // Best effort only.
                    }

                    _activeServer = null;
                }
            }

            if (_isPrimary)
            {
                try
                {
                    _mutex.ReleaseMutex();
                }
                catch
                {
                    // The mutex may already have been released.
                }
            }

            try
            {
                _mutex.Dispose();
            }
            catch
            {
                // Best effort only.
            }

            try
            {
                _cancellation.Dispose();
            }
            catch
            {
                // Best effort only.
            }
        }
    }
}
