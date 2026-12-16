using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Monocle;

using _PixelHudRenderer = Celeste.Mod.UI.PixelHudRenderer;

namespace Celeste.Mod.UI {
    public class PixelHudRenderer : Renderer {

        public static VirtualRenderTarget Buffer;

        public static void BeginRender(BlendState blend = null, SamplerState sampler = null) {
            Draw.SpriteBatch.Begin(
                SpriteSortMode.Deferred,
                blend ?? BlendState.AlphaBlend,
                sampler ?? SamplerState.LinearClamp,
                DepthStencilState.Default,
                RasterizerState.CullNone,
                null,
                Matrix.Identity
            );
        }

        public static void EndRender() {
            Draw.SpriteBatch.End();
        }

        public override void BeforeRender(Scene scene) {
            Everest.Events.PixelHudRenderer.BeforeRender(this, scene);

            Engine.Graphics.GraphicsDevice.SetRenderTarget(Buffer);
            Engine.Graphics.GraphicsDevice.Clear(Color.Transparent);
            RenderContent(scene);
        }

        public override void Render(Scene scene) {
            Draw.SpriteBatch.Begin(
                SpriteSortMode.Deferred,
                BlendState.AlphaBlend,
                SamplerState.LinearClamp,
                DepthStencilState.Default,
                RasterizerState.CullNone,
                null,
                Matrix.CreateScale(6f) * Engine.ScreenMatrix
            );
            Draw.SpriteBatch.Draw(Buffer, new Vector2(-1f, -1f), Color.White);
            Draw.SpriteBatch.End();
        }

        public void RenderContent(Scene scene) {
            if (!scene.Entities.HasVisibleEntities(patch_Tags.PixelHUD))
                return;

            BeginRender(null, null);
            scene.Entities.RenderOnly(patch_Tags.PixelHUD);
            EndRender();
        }

    }
}

namespace Celeste.Mod {
    public static partial class Everest {
        public static partial class Events {
            public static class PixelHudRenderer {
                public delegate void BeforeRenderHandler(_PixelHudRenderer renderer, Scene scene);
                /// <summary>
                /// Called at the beginning of <see cref="_PixelHudRenderer.BeforeRender"/>.
                /// Note that this happens before clearing and drawing to the buffer, if applicable.
                /// </summary>
                public static event BeforeRenderHandler OnBeforeRender;
                internal static void BeforeRender(_PixelHudRenderer renderer, Scene scene)
                    => OnBeforeRender?.Invoke(renderer, scene);
            }
        }
    }
}
