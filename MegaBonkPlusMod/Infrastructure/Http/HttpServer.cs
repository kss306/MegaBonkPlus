using System;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using MegaBonkPlusMod.Core;
using MegaBonkPlusMod.Utils;

namespace MegaBonkPlusMod.Infrastructure.Http;

public class HttpServer
{
    private readonly ControllerRouter _controllerRouter;
    private readonly HttpListener _listener;
    private readonly Assembly _pluginAssembly;

    private bool _browserOpened;
    private bool _isRunning;

    public HttpServer(ControllerRouter controllerRouter)
    {
        _controllerRouter = controllerRouter;
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{ModConfig.WebServerPort.Value}/");
        _pluginAssembly = Assembly.GetExecutingAssembly();
    }

    public void Start()
    {
        if (_isRunning) return;

        _isRunning = true;
        Task.Run(RunServerLoop);
        ModLogger.LogDebug($"HttpServer start requested at http://localhost:{ModConfig.WebServerPort.Value}/");

        TryOpenBrowser();
    }

    public void Stop()
    {
        _isRunning = false;
        try
        {
            _listener?.Stop();
            _listener?.Close();
        }
        catch (Exception)
        {
            /* Ignore */
        }
    }

    private async void RunServerLoop()
    {
        try
        {
            try
            {
                // Wine's HTTP.sys emulation throws on writes to aborted client connections;
                // surface them as normal write failures instead of tearing down the listener.
                _listener.IgnoreWriteExceptions = true;
                _listener.Start();
                ModLogger.LogInfo($"HttpServer listening on http://localhost:{ModConfig.WebServerPort.Value}/");
            }
            catch (HttpListenerException ex)
            {
                _isRunning = false;
                ModLogger.LogError($"HttpServer failed to start: {ex.Message}");
                return;
            }

            while (_isRunning)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception) when (!_isRunning)
                {
                    break; // listener stopped
                }

                ModLogger.LogHttp($"[{context.Request.HttpMethod}] {context.Request.Url.AbsolutePath}");

                // Handle the request off the accept loop: a slow or stalled response must not
                // block accepting the remaining (parallel) browser requests.
                _ = Task.Run(() => ProcessRequest(context));
            }
        }
        catch (Exception ex)
        {
            if (_isRunning && ex is not ObjectDisposedException)
                ModLogger.LogTrace($"HttpServer loop error: {ex}");
        }
    }

    private void ProcessRequest(HttpListenerContext context)
    {
        try
        {
            // Wine's HTTP.sys emulation does not reliably release reused keep-alive connections,
            // so force "Connection: close" for every response.
            context.Response.KeepAlive = false;

            if (_controllerRouter.HandleRequest(context))
            {
                ModLogger.LogHttp($"[HttpServer] Controller handled {context.Request.Url.AbsolutePath}");
                return;
            }

            if (context.Request.HttpMethod == "GET")
            {
                HandleEmbeddedRequest(context);
            }
            else
            {
                context.Response.StatusCode = 404;
                CloseResponse(context);
            }
        }
        catch (Exception ex)
        {
            ModLogger.LogError($"[HttpServer] Request handler crashed for {context.Request.Url.AbsolutePath}: {ex}");
            try
            {
                context.Response.StatusCode = 500;
            }
            catch (Exception)
            {
                /* client already gone */
            }

            CloseResponse(context);
        }

        ModLogger.LogHttp($"[HttpServer] Finished request {context.Request.Url.AbsolutePath}");
    }

    private void HandleEmbeddedRequest(HttpListenerContext context)
    {
        var urlPath = context.Request.Url.AbsolutePath;
        if (urlPath == "/") urlPath = "/index.html";

        var resourcePath = "MegaBonkPlusMod.Frontend" + urlPath.Replace('/', '.');

        try
        {
            using (var resourceStream = _pluginAssembly.GetManifestResourceStream(resourcePath))
            {
                if (resourceStream == null)
                {
                    context.Response.StatusCode = 404;
                    return;
                }

                context.Response.StatusCode = 200;
                context.Response.ContentType = GetMimeType(urlPath);
                // Explicit length: without it the response is chunked and Wine's emulation
                // leaves the connection in a state where later requests never arrive.
                context.Response.ContentLength64 = resourceStream.Length;
                resourceStream.CopyTo(context.Response.OutputStream);
            }
        }
        catch (Exception ex)
        {
            ModLogger.LogTrace($"Error serving file '{resourcePath}': {ex}");
            try
            {
                context.Response.StatusCode = 500;
            }
            catch (Exception)
            {
                /* client already gone */
            }
        }
        finally
        {
            // Response.Close() closes the output stream; close exactly once (the old double
            // close raced on Wine and left connections dangling).
            CloseResponse(context);
        }
    }

    private static void CloseResponse(HttpListenerContext context)
    {
        try
        {
            context.Response.Close();
        }
        catch (Exception)
        {
            /* client already gone */
        }
    }

    private string GetMimeType(string path)
    {
        if (path.EndsWith(".js")) return "application/javascript";
        if (path.EndsWith(".css")) return "text/css";
        if (path.EndsWith(".html")) return "text/html";
        if (path.EndsWith(".png")) return "image/png";
        if (path.EndsWith(".jpg") || path.EndsWith(".jpeg")) return "image/jpeg";
        return "application/octet-stream";
    }

    private void TryOpenBrowser()
    {
        if (_browserOpened) return;
        _browserOpened = true;

        var url = $"http://localhost:{ModConfig.WebServerPort.Value}/";

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            };
            Process.Start(psi);

            ModLogger.LogInfo($"Opened browser at {url}");
        }
        catch (Exception ex)
        {
            ModLogger.LogError($"Failed to open browser: {ex.Message}");
        }
    }
}
