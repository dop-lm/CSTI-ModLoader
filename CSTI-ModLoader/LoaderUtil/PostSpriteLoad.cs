using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
// using JeremyAnsel.Media.Dds;
using UnityEngine;
using static ModLoader.ResourceLoadHelper;

namespace ModLoader.LoaderUtil;

public class ImageEntry
{
    public readonly string ImgPath;
    public readonly string DdsPath;
    public readonly string Name;

    public ImageEntry(string imgPath)
    {
        ImgPath = imgPath;
        Name = Path.GetFileNameWithoutExtension(imgPath);
        var ddsPath = Path.ChangeExtension(imgPath, "dds");
        if (File.Exists(ddsPath))
        {
            DdsPath = ddsPath;
            return;
        }

        var fId = imgPath.Substring(imgPath.LastIndexOf(PicturePat, StringComparison.Ordinal)).Substring(8);
        var resourcePat = imgPath.Substring(0,
            imgPath.LastIndexOf(ResourcePat, StringComparison.Ordinal) - 1);
        ddsPath = Path.Combine(resourcePat, ResourcePat, "Dxt", Path.ChangeExtension(fId, "dds"));
        if (File.Exists(ddsPath))
        {
            DdsPath = ddsPath;
        }
    }
}

public static class PostSpriteLoad
{
    public class PostSetter
    {
        private readonly Action<object, object> SetterFunc;
        private readonly object ToSetObj;
        private readonly string SpriteId;

        public PostSetter(Action<object, object> setterFunc, object toSetObj, string spriteId)
        {
            SetterFunc = setterFunc;
            ToSetObj = toSetObj;
            SpriteId = spriteId;
        }

        public void Set()
        {
            if (!SpriteDict.TryGetValue(SpriteId, out var sprite)) return;
            try
            {
                SetterFunc(ToSetObj, sprite);
            }
            catch (Exception e)
            {
                // 单个字段赋值失败不再静默，否则会连带整条加载流程中断。
                Debug.LogWarning($"[ModLoader] 设置 Sprite 失败 {SpriteId}: {e.GetType().Name} {e.Message}");
            }
        }
    }

    public static void PostSetEnQueue(this object o, Action<object, object> setter, string id)
    {
        var postSetter = new PostSetter(setter, o, id);
        if (PostSetQueue.TryGetValue(id, out var queue))
        {
            queue.Enqueue(postSetter);
        }
        else
        {
            PostSetQueue[id] = new Queue<PostSetter>(new[] {postSetter});
        }
    }

    public static readonly Dictionary<string, Queue<PostSetter>> PostSetQueue = new();

    public static readonly Queue<Task<(List<(byte[] dat, ImageEntry entry)> sprites, string modName)>>
        SpriteLoadQueue = new();

    public static bool NoMoreSpriteLoadQueue;

    public static bool CanEnd;
    public static bool BeginCompress;
    public static CoroutineController Controller;

    /// <summary>
    ///     本模组宿主上的 Unity 协程在 Awake 之后不再恢复（实测只跑到第一个 yield），
    ///     因此改由 GameLoad.Update 的后缀每帧推进一次 MoveNext，
    ///     语义与 yield return null 等价（本流程没有嵌套 IEnumerator 与计时等待）。
    /// </summary>
    public static IEnumerator Routine;

    public static void ArmPump(IEnumerator routine)
    {
        Routine = routine;
    }

    public static void Pump()
    {
        if (Routine == null) return;
        try
        {
            if (!Routine.MoveNext())
            {
                Routine = null;
            }
        }
        catch (Exception e)
        {
            Routine = null;
            Debug.LogWarning($"[ModLoader] 图片加载流程异常中断: {e}");
        }
    }

    public static readonly Queue<Texture2D> ShouldCompress = new();

    /// <summary>
    ///     Unity 的 Texture2D.Compress 要求宽高都是 4 的倍数，否则会打印
    ///     "dimensions are not multiples of 4. Compress will not work." 并拒绝压缩。
    ///     模组图标常常不是 4 的倍数，先判断再压，避免每次加载刷一堆 Error。
    /// </summary>
    public static bool CanCompress(Texture2D texture)
    {
        return texture != null && texture.width > 0 && texture.height > 0 &&
               texture.width % 4 == 0 && texture.height % 4 == 0;
    }

    public static void ToCompress(this Texture2D texture2D)
    {
        if (CanCompress(texture2D))
            ShouldCompress.Enqueue(texture2D);
    }

    public static IEnumerator CompressOnLate()
    {
        while (!BeginCompress)
        {
            yield return null;
        }

        while (SpriteLoadQueue.Count > 0 || !NoMoreSpriteLoadQueue)
        {
            if (SpriteLoadQueue.Count == 0)
            {
                yield return null;
                continue;
            }

            var task = SpriteLoadQueue.Dequeue();
            while (!task.IsCompleted)
            {
                yield return null;
            }

            List<(byte[] dat, ImageEntry entry)> sprites;
            string modName;
            try
            {
                (sprites, modName) = task.Result;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ModLoader] 模组图片读取失败: {e.GetType().Name} {e.Message}");
                continue;
            }

            if (sprites == null) continue;

            var loadStartTime = DateTime.Now;
            foreach (var (dat, imageEntry) in sprites)
            {
                var startTime = DateTime.Now;
                if ((startTime - loadStartTime).TotalMilliseconds > 25)
                {
                    loadStartTime = startTime;
                    yield return null;
                }

                var t2d = new Texture2D(0, 0, TextureFormat.RGBA32, 0, false);
                bool loaded;
                try
                {
                    loaded = t2d.LoadImage(dat);
                }
                catch (Exception e)
                {
                    loaded = false;
                    Debug.LogWarning($"[ModLoader] 图片解码异常 {imageEntry.Name}: {e.Message}");
                }

                if (!loaded || t2d.width <= 0 || t2d.height <= 0)
                {
                    // 解码失败时不生成 0×0 的退化 Sprite，跳过并留痕。
                    Debug.LogWarning($"[ModLoader] 图片解码失败 {imageEntry.Name}");
                    continue;
                }

                var spriteSize = new Rect(0, 0, t2d.width, t2d.height);

                if (imageEntry.DdsPath == null && !TexCompatibilityMode.Value && CanCompress(t2d))
                {
                    t2d.Compress(false);
                    if (t2d.width <= 0 || t2d.height <= 0)
                    {
                        // 压缩把纹理压没了：退回未压缩重载，避免整张卡空白。
                        Debug.LogWarning($"[ModLoader] 纹理压缩失败，改用未压缩 {imageEntry.Name}");
                        t2d = new Texture2D(0, 0, TextureFormat.RGBA32, 0, false);
                        t2d.LoadImage(dat);
                        spriteSize = new Rect(0, 0, t2d.width, t2d.height);
                        if (t2d.width <= 0 || t2d.height <= 0) continue;
                    }
                }

                var sprite = Sprite.Create(t2d, spriteSize,
                    Vector2.one * 0.5f, 100, 0, SpriteMeshType.FullRect);
                sprite.name = imageEntry.Name;

                if (!SpriteDict.ContainsKey(imageEntry.Name))
                {
                    SpriteDict.Add(imageEntry.Name, sprite);
                    if (!PostSetQueue.TryGetValue(imageEntry.Name, out var postSetters)) continue;
                    while (postSetters.Count > 0)
                    {
                        var postSetter = postSetters.Dequeue();
                        postSetter.Set();
                    }

                    PostSetQueue.Remove(imageEntry.Name);
                }
                else
                {
                    Debug.LogWarningFormat("{0} SpriteDict Same Key was Add {1}", modName, imageEntry.Name);
                }
            }
        }

        while (!CanEnd)
        {
            yield return null;
        }

        foreach (var (_, queue) in PostSetQueue)
        {
            while (queue.Count > 0)
            {
                var postSetter = queue.Dequeue();
                postSetter.Set();
            }
        }

        var graphicsArray = Resources.FindObjectsOfTypeAll<CardGraphics>();
        foreach (var graphics in graphicsArray.Where(graphics => graphics && graphics.CardLogic))
        {
            try
            {
                if (graphics)
                    graphics.Setup(graphics.CardLogic);
            }
            catch (Exception e)
            {
                CommonLogger.LogError(e);
            }
        }

        ShowLoadSuccess += 1.2f;

        while (ShouldCompress.Count > 0)
        {
            var timeStart = DateTime.Now;
            while ((DateTime.Now - timeStart).TotalMilliseconds < 25 && ShouldCompress.Count > 0)
            {
                for (var i = 0; i < 4; i++)
                {
                    // 队列可能不足 4 个，先判空，避免 Dequeue 抛异常打断整个流程。
                    if (ShouldCompress.Count == 0) break;
                    var texture2D = ShouldCompress.Dequeue();
                    if (CanCompress(texture2D)) texture2D.Compress(false);
                }
            }

            yield return null;
        }
    }
}
