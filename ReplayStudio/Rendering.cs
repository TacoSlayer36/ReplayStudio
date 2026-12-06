using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using Microsoft.Diagnostics.Runtime;
using ReplayMod.Replay;
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace ReplayStudio;

// Basically entirely vibecoded :(
public static class Rendering
{
    public static bool RENDERING = false;
    public static float StartTime => Config.StartTime.EditedValue;
    public static float EndTime => Config.EndTime.EditedValue;
    public static int FPS => Config.FPS.EditedValue;
    public static int width => Config.Width.EditedValue;
    public static int height => Config.Height.EditedValue;
    public static string outputFolder => Config.Output.EditedValue;

    public static Stopwatch lastFrameRenderTime = new();
    public static List<double> frameRenderTimes = new();
    public static double avgFrameRenderTime => frameRenderTimes.Average();
    public static int FramesToRender => (int)((EndTime - StartTime) * FPS);

    public static bool CircumventRendering = false;

    // How many undrained frames we'll hold in memory before the main thread
    // blocks on Add(). Tune based on width*height*4 bytes per frame.
    private const int MaxBufferedFrames = 120;

    // MSAA sample count for the render target. 1/2/4/8 are the valid values;
    // most platforms support 8. This is what actually smooths edges — the
    // Bilinear FilterMode on the old RenderTexture did nothing for capture,
    // since that only affects how a texture is *sampled elsewhere*, not how
    // the camera renders into it.
    private const int MsaaSamples = 8;

    private static RenderTexture renderTexture;   // MSAA target the camera renders into
    private static RenderTexture resolveTexture;  // non-MSAA target, resolved via Blit, used for color readback
    private static RenderTexture resolveDepthTexture; // non-MSAA target used for depth visualization readback
    private static int frameIndex = 0;
    private static object renderSetupRoutine;
    private static object renderRoutine;

    private static BlockingCollection<FrameData> frameQueue;
    private static Task writerTask;
    private static CancellationTokenSource writerCts;

    // Tracks GPU readbacks that have been requested but haven't completed yet,
    // so StopRender() can wait for all of them to land in frameQueue instead
    // of finalizing early and silently dropping trailing frames.
    private static int pendingReadbacks = 0;

    private static readonly ArrayPool<byte> BufferPool = ArrayPool<byte>.Shared;

    static float stepSize => 1f / FPS;

    public static void Render()
    {
        throw new Exception("Rendering is not supported on this version");

        if (!ReplayAPI.IsReplayActive) return;
        renderRoutine = MelonCoroutines.Start(setup());

        IEnumerator setup()
        {
            ReplayAPI.TogglePlayback(false);
            ReplayAPI.Seek(StartTime);

            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            Time.captureFramerate = FPS;

            renderTexture = new RenderTexture(width, height, 24)
            {
                antiAliasing = MsaaSamples
            };
            renderTexture.Create();

            // Readback source: same size, no MSAA. Graphics.Blit performs the
            // MSAA resolve for us when copying from an MSAA RT into this one.
            resolveTexture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32)
            {
                antiAliasing = 1
            };
            resolveTexture.Create();

            // Separate target for the depth visualization (also non-MSAA)
            resolveDepthTexture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32)
            {
                antiAliasing = 1
            };
            resolveDepthTexture.Create();

            Directory.CreateDirectory(outputFolder);

            CameraController.Camera.targetTexture = renderTexture;
            CameraController.Camera.allowMSAA = true;

            // ensure URP generates _CameraDepthTexture even when rendering to a targetTexture
            var camData = CameraController.Camera.GetComponent<UniversalAdditionalCameraData>();
            if (camData != null)
            {
                camData.requiresDepthTexture = true;
            }

            frameIndex = 0;
            pendingReadbacks = 0;
            frameQueue = new BlockingCollection<FrameData>(boundedCapacity: MaxBufferedFrames);
            writerCts = new CancellationTokenSource();
            writerTask = Task.Run(() => WriterLoop(writerCts.Token));

            yield return new WaitForSeconds(2f);

            RENDERING = true;
            renderRoutine = MelonCoroutines.Start(render());

            frameRenderTimes.Clear();
            frameRenderTimes.Add(0.8f); // Seconds Per Frame on my machine
            lastFrameRenderTime.Restart();

            ReplayAPI.TogglePlayback(true);

            while (frameIndex <= FramesToRender)
            {
                yield return null;
            }

            StopRender();
        }

        IEnumerator render()
        {
            while (true)
            {
                if (!RENDERING) yield break;

                yield return new WaitForEndOfFrame();
                HandleRendering();
            }
        }
    }

    public static void StopRender()
    {
        if (renderSetupRoutine != null) MelonCoroutines.Stop(renderSetupRoutine);
        renderSetupRoutine = null;
        if (renderRoutine != null) MelonCoroutines.Stop(renderRoutine);
        renderRoutine = null;
        RENDERING = false;

        lastFrameRenderTime.Reset();
        frameRenderTimes.Clear();

        ReplayAPI.TogglePlayback(false);
        Time.captureFramerate = 0;
        CameraController.Camera.targetTexture = null;

        // Wait for every in-flight AsyncGPUReadback to land in frameQueue
        // before we tell the queue no more items are coming. Without this,
        // a request still in flight when we call CompleteAdding() would
        // throw when its callback tries to Add(), and that frame would
        // silently vanish.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (pendingReadbacks > 0 && sw.Elapsed.TotalSeconds < 30)
        {
            AsyncGPUReadback.WaitAllRequests();
        }
        if (pendingReadbacks > 0)
        {
            MelonLogger.Warning($"{pendingReadbacks} GPU readbacks never completed; those frames were dropped.");
        }

        renderTexture.Release();
        resolveTexture.Release();
        resolveDepthTexture.Release();

        // Stop accepting new frames, let the writer drain what's queued,
        // then wait for it to finish so we don't lose buffered frames.
        frameQueue?.CompleteAdding();
        try
        {
            writerTask?.Wait();
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"Writer thread error: {ex}");
        }

        frameQueue?.Dispose();
        frameQueue = null;
        writerCts?.Dispose();
        writerCts = null;
    }

    // Runs on the main thread. Kicks off an async GPU readback and returns
    // immediately — no ReadPixels stall, no PNG encoding here. One request
    // is issued per engine frame no matter how long earlier requests take
    // to complete, so nothing is ever skipped.
    public static void HandleRendering(bool isDepthPass = false)
    {
        if (CircumventRendering) return;

        frameRenderTimes.Add(lastFrameRenderTime.Elapsed.TotalSeconds);
        lastFrameRenderTime.Restart();
        TimeSpan eta = TimeSpan.FromSeconds(avgFrameRenderTime * (FramesToRender - frameIndex));

        Core.Instance.LoggerInstance.Msg(
            $"Rendering frame {frameIndex}/{FramesToRender}, ETA: {eta.ToString("c")}");

        CameraController.Camera.Render();

        // Resolve MSAA into the non-MSAA color texture
        Graphics.Blit(renderTexture, resolveTexture);

        int capturedIndex = frameIndex++;

        // INCREMENT HERE: Track in-flight requests so StopRender waits for them
        // Color readback
        Interlocked.Increment(ref pendingReadbacks);
        string folderAtRequest = outputFolder;
        AsyncGPUReadback.Request((Texture)resolveTexture, 0,
            new System.Action<AsyncGPUReadbackRequest>(r => OnReadbackComplete(r, capturedIndex, folderAtRequest, isDepthPass: false)));

        // Depth readback: if we have a depth visualization material, render it
        // into a separate resolve target and request a readback for it as well.
        if (DepthPass.DepthPassMat != null)
        {
            // The depth shader reads _CameraDepthTexture globally, so blit using the depth material.
            Graphics.Blit(null, resolveDepthTexture, DepthPass.DepthPassMat);

            Interlocked.Increment(ref pendingReadbacks);
            AsyncGPUReadback.Request((Texture)resolveDepthTexture, 0,
                new System.Action<AsyncGPUReadbackRequest>(r => OnReadbackComplete(r, capturedIndex, folderAtRequest, isDepthPass: true)));
        }
    }

    private static void OnReadbackComplete(AsyncGPUReadbackRequest request, int index, string folder, bool isDepthPass)
    {
        Interlocked.Decrement(ref pendingReadbacks);

        if (request.hasError)
        {
            MelonLogger.Error($"GPU readback failed for frame {index} (isDepth={isDepthPass})");
            return;
        }

        // Local snapshot check in case StopRender disposes the queue
        var queue = frameQueue;
        if (queue == null || queue.IsAddingCompleted)
        {
            return;
        }

        var data = request.GetData<byte>();
        byte[] managedData = data.ToArray();

        byte[] buffer = BufferPool.Rent(managedData.Length);
        Buffer.BlockCopy(managedData, 0, buffer, 0, managedData.Length);

        var frame = new FrameData
        {
            Index = index,
            Length = data.Length,
            Pixels = buffer,
            Width = request.width,
            Height = request.height,
            Folder = folder,
            IsDepth = isDepthPass
        };

        try
        {
            queue.Add(frame);
        }
        catch (InvalidOperationException)
        {
            BufferPool.Return(buffer);
        }
    }

    private struct FrameData
    {
        public int Index, Length, Width, Height;
        public string Folder;
        public byte[] Pixels;
        public bool IsDepth;
    }

    private static void WriterLoop(CancellationToken token)
    {
        // Register this .NET thread with the IL2CPP GC domain
        IL2CPP.il2cpp_thread_attach(IL2CPP.il2cpp_domain_get());

        foreach (var frame in frameQueue.GetConsumingEnumerable())
        {
            if (token.IsCancellationRequested) break;

            try
            {
                var pixels = frame.Pixels;
                var il2cppPixels = new Il2CppStructArray<byte>(pixels);

                byte[] png = ImageConversion.EncodeArrayToPNG(
                    il2cppPixels.Cast<Il2CppSystem.Array>(),
                    GraphicsFormat.R8G8B8A8_UNorm,
                    (uint)frame.Width, (uint)frame.Height);

                Directory.CreateDirectory(frame.Folder + "_color");  // cheap if it exists
                Directory.CreateDirectory(frame.Folder + "_depth");

                string suffix = frame.IsDepth ? "_depth" : "_color";
                File.WriteAllBytes(Path.Combine(frame.Folder, suffix, $"frame_{frame.Index:D5}{suffix}.png"), png);
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"Failed writing frame {frame.Index}: {ex}");
            }
            finally
            {
                BufferPool.Return(frame.Pixels);
            }
        }
    }
}