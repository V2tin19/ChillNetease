using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace ChillNetease.Plugin
{
    public static partial class NeteaseUi
    {
        static Image loopImage, nextImage, playImage;
        static float findPlayerAt, hoverStart;
        static bool rightDown, hovering;
        static Texture2D outline, solid, heartInset;
        const float HeartStroke = .055f;
        static Rect FavBar;
        static bool HeartVisible => !ExitOverlayGuard.Hidden && favSong>0 && FavBar.width>0;
        static float Unit => Mathf.Clamp(FavBar.width*.78f,24,44);
        static Rect FavArea => choices==null ? FavBar :
            new Rect(Mathf.Clamp(FavBar.center.x-Unit*5,0,Mathf.Max(0,Screen.width-Unit*10)),
                     FavBar.y-Unit*7,Unit*10,Unit*7+FavBar.height);

        static bool fallbackHeart;
        static string heartLog;
        static Rect HeartPosition()
        {
            Rect native=default;
            try { native=NativeHeartPosition(); }
            catch(System.Exception ex)
            {
                if(!fallbackHeart) Plugin.LogWarn("[Heart] Anchor: "+ex.Message);
            }
            fallbackHeart=native.width<=0 || native.center.y<Screen.height*.72f;
            if(!fallbackHeart) return native;
            // Reference client 2560 x 1494: playback controls centered 132 px above bottom.
            float scale=Mathf.Min(Screen.height/1484f,Screen.width/2560f);
            float size=Mathf.Max(24,46*scale);
            float x=Screen.width*.5f+500*scale;
            float y=Screen.height-132*scale;
            return new Rect(Mathf.Round(x-size/2),Mathf.Round(y-size/2),size,size);
        }

        static Rect NativeHeartPosition()
        {
            if(loopImage==null || nextImage==null || !loopImage.isActiveAndEnabled)
            {
                if(Time.unscaledTime<findPlayerAt) return default;
                findPlayerAt=Time.unscaledTime+1;
                var view=UnityEngine.Object.FindObjectOfType<Bulbul.Mobile.MusicPlayerViewForMobile>();
                if(view==null) return default;
                var fields=Traverse.Create(view);
                playImage=fields.Field("_playOrPauseButtonImage").GetValue<Image>();
                loopImage=fields.Field("_loopChangeButtonImage").GetValue<Image>();
                nextImage=fields.Field("_nextMusicButtonImage").GetValue<Image>();
            }
            if(!loopImage || !nextImage || !loopImage.isActiveAndEnabled || !nextImage.isActiveAndEnabled
                || loopImage.canvasRenderer.GetInheritedAlpha()<.05f) return default;
            var canvas=loopImage.canvas?.rootCanvas;
            if(!canvas || !canvas.enabled) return default;
            var camera=canvas.renderMode==RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
            Vector2 Center(RectTransform rect) => RectTransformUtility.WorldToScreenPoint(camera, rect.TransformPoint(rect.rect.center));
            var loop=Center(loopImage.rectTransform);
            var next=Center(nextImage.rectTransform);
            float step=loop.x-next.x;
            if(playImage && playImage.isActiveAndEnabled)
            {
                var play=Center(playImage.rectTransform);
                if(Mathf.Abs(play.y-loop.y)<step*.5f) loop.y=play.y;
            }
            if(step<12 || step>Screen.width*.15f || Mathf.Abs(loop.y-next.y)>step*.5f) return default;
            float size=step*.86f;
            float x=loop.x+step;
            if(x+size/2>Screen.width || loop.y<size/2 || loop.y>Screen.height) return default;
            return new Rect(Mathf.Round(x-size/2), Mathf.Round(Screen.height-loop.y-size/2),size,size);
        }

        // Two rounded lobes joined by tangent diagonals. Supersampled once per state.
        static Texture2D HeartMask(bool filled, float inset=0f)
        {
            const int n=128;
            var tex=new Texture2D(n,n,TextureFormat.RGBA32,true){filterMode=FilterMode.Trilinear,wrapMode=TextureWrapMode.Clamp};
            var pixels=new Color32[n*n];
            for(int y=0;y<n;y++)
            for(int x=0;x<n;x++)
            {
                float a=Mathf.Abs((x+.5f)/n-.5f);
                float b=(y+.5f)/n-.6f;
                float dx=a-.20f;
                float d=b < -.172534f ? (a-b-.20f)*.707107f-.244f : Mathf.Sqrt(dx*dx+b*b)-.244f;
                if(a<.20f && b<(.20f-a)*.699f)
                {
                    float notch=b-.139785f;
                    d=Mathf.Max((a-b-.20f)*.707107f-.244f,-Mathf.Sqrt(a*a+notch*notch));
                }
                d+=inset;
                if(!filled) d=Mathf.Abs(d+HeartStroke/2)-HeartStroke/2;
                pixels[y*n+x]=new Color32(255,255,255,(byte)(255*Mathf.Clamp01(.5f-d*n)));
            }
            tex.SetPixels32(pixels);
            tex.Apply(true,true);
            return tex;
        }

        static void DrawHeart(Rect bar,bool liked,bool hover)
        {
            if(!outline) outline=HeartMask(false);
            if(!solid) solid=HeartMask(true);
            if(!heartInset) heartInset=HeartMask(true,HeartStroke);
            var mask=liked ? solid : outline;
            var old=GUI.color;
            float size=bar.width*(hover ? .91f : .82f);
            var r=new Rect(bar.center.x-size/2,bar.center.y-size*.556f,size,size);
            float shift=Mathf.Max(1,size*.028f);
            float alpha=favBusy ? .65f+.25f*Mathf.Sin(Time.unscaledTime*9) : favKnown ? 1f : .48f;
            void Layer(float offset,Color c)
            {
                var dest=r;
                dest.x+=offset;
                c.a*=alpha;
                GUI.color=c;
                GUI.DrawTexture(dest,mask);
            }
            try
            {
                Layer(-shift,new Color(.05f,.89f,1,.93f));
                Layer(shift,new Color(1,.09f,.66f,.94f));
                Layer(0,Color.white);
                if(liked)
                {
                    mask=heartInset;
                    Layer(0,new Color(1f,.15f,.39f));
                }
            }
            finally { GUI.color=old; }
        }
    }
}
