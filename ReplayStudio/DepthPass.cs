using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using MelonLoader;
using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using RGUtils = UnityEngine.Rendering.RenderGraphModule.Util.RenderGraphUtils;

namespace ReplayStudio
{
    [RegisterTypeInIl2Cpp]
    public class DepthVisPass : ScriptableRenderPass
    {
        public DepthVisPass(IntPtr ptr) : base(ptr) { }
        public DepthVisPass() : base(ClassInjector.DerivedConstructorPointer<DepthVisPass>())
            => ClassInjector.DerivedConstructorBody(this);

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            if (DepthPass.DepthPassMat == null) return;

            UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
            if (resourceData == null || !resourceData.activeColorTexture.IsValid()) return;

            // No source texture needed — the shader reads the global
            // _CameraDepthTexture directly rather than sampling a passed-in source.
            IBaseRenderGraphBuilder builder = RGUtils.AddBlitPass(
                renderGraph,
                new RGUtils.BlitMaterialParameters(
                    TextureHandle.nullHandle,
                    resourceData.activeColorTexture,
                    DepthPass.DepthPassMat, 0),
                "TacoToppings DepthVis", true, "", 0);

            builder.UseAllGlobalTextures(true); // exposes _CameraDepthTexture to the shader
            builder.Cast<Il2CppSystem.IDisposable>().Dispose();
        }
    }

    public static class DepthPass
    {
        public static Material DepthPassMat;

        private static DepthVisPass pass;
        private static bool hooked;
        private static bool classRegistered;

        private static readonly Il2CppSystem.Action<ScriptableRenderContext, Camera> beginCamHandler =
            DelegateSupport.ConvertDelegate<Il2CppSystem.Action<ScriptableRenderContext, Camera>>(
                new System.Action<ScriptableRenderContext, Camera>(OnBeginCameraRendering));
        public static void SetDepthPassRange(float min, float max)
        {
            DepthPassMat.SetFloat("_MinDist", min);
            DepthPassMat.SetFloat("_MaxDist", max);
        }

        public static void Enable()
        {
            if (!classRegistered)
            {
                try { ClassInjector.RegisterTypeInIl2Cpp<DepthVisPass>(); }
                catch (Exception e) { MelonLoader.MelonLogger.Warning("DepthVisPass registration failed: " + e.Message); }
                classRegistered = true;
            }

            if (pass == null)
            {
                pass = new DepthVisPass
                {
                    renderPassEvent = RenderPassEvent.AfterRenderingTransparents,
                    requiresIntermediateTexture = true
                };
                pass.ConfigureInput(ScriptableRenderPassInput.Depth);
            }

            if (!hooked)
            {
                hooked = true;
                RenderPipelineManager.beginCameraRendering += beginCamHandler;
            }
        }

        public static void Disable()
        {
            if (hooked)
            {
                hooked = false;
                RenderPipelineManager.beginCameraRendering -= beginCamHandler;
            }
        }

        private static void OnBeginCameraRendering(ScriptableRenderContext context, Camera cam)
        {
            if (cam == null || DepthPassMat == null) return;

            UniversalAdditionalCameraData data = cam.GetComponent<UniversalAdditionalCameraData>();
            ScriptableRenderer renderer = data == null ? null : data.scriptableRenderer;
            if (renderer == null || cam.targetTexture != null) return;

            data.requiresDepthTexture = true;
            renderer.EnqueuePass(pass);
        }
    }
}