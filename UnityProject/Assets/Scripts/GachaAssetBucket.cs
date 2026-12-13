using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif
using UnityEngine;
using UnityEngine.Networking;

namespace SekaiGacha
{
    // 单张卡牌的卡面和获得语音运行时从 Moesekai 资源桶下载；演出资源已打包进工程，不访问官方服务器。
    // 与原版 GachaDisplayState 相同：★2 用 member_gacha 的立绘且不播语音，★3 以上用卡面并播语音。
    public sealed class GachaAssetBucket
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] static extern int SekaiGachaStartImageLoad(string path, string hostsCsv);
        [DllImport("__Internal")] static extern int SekaiGachaPollImageLoad(int handle, out int width, out int height, out int status, out IntPtr pixelsPtr, out int pixelsLen);
        [DllImport("__Internal")] static extern string SekaiGachaGetImageError(int handle);
        [DllImport("__Internal")] static extern void SekaiGachaReleaseImageLoad(int handle);
#endif
        public const string AssetSourceMain = "main";
        public const string AssetSourceBackup = "backup";
        // 两条线是同一份资源，默认顺序与 Moesekai 主站一致：主线 storage.pjsk.moe（Cloudflare）失败时换备用线
        // storage.exmeaning.com（EdgeOne）；宿主指定 backup 时顺序相反；资源不存在（404）时不再重试。
        static readonly string[] MainHosts = { "https://storage.pjsk.moe", "https://storage.exmeaning.com" };
        static readonly string[] BackupHosts = { "https://storage.exmeaning.com", "https://storage.pjsk.moe" };
        const string Region = "jp";
        string assetSource = AssetSourceMain;
        public string AssetSource
        {
            get => assetSource;
            set => assetSource = value == AssetSourceBackup ? AssetSourceBackup : AssetSourceMain;
        }
        public static bool IsValidAssetSource(string value) => value == AssetSourceMain || value == AssetSourceBackup;
        string[] OrderedHosts() => assetSource == AssetSourceBackup ? BackupHosts : MainHosts;
        public static string UserAgent => "SekaiGacha/" + Application.version + " (" + Application.platform + "; Unity " + Application.unityVersion + ")";

        public sealed class Card
        {
            public Texture2D Art;
            public Texture2D Thumbnail;
            // ★2 和没有获得语音的少数 ★3/★4 为 null。
            public AudioClip Voice;
            // 只有特训后卡面（初始即特训）的卡，原版改用 afterTraining 演出。
            public bool AfterTrainingOnly;
            public void Release()
            {
                if (Art) UnityEngine.Object.Destroy(Art);
                if (Thumbnail) UnityEngine.Object.Destroy(Thumbnail);
                if (Voice) UnityEngine.Object.Destroy(Voice);
            }
        }

        readonly MonoBehaviour runner;
        public GachaAssetBucket(MonoBehaviour runner) { this.runner = runner; }

        // 并行下载 into 中还没有的卡；卡面缺失视为失败，语音缺失按无语音处理。
        public IEnumerator Load(IEnumerable<GachaCard> cards, IDictionary<string, Card> into)
        {
            var hosts = OrderedHosts();
            var jobs = cards.GroupBy(card => card.Id).Select(group => group.First()).Where(card => !into.ContainsKey(card.Id)).Select(card => new Job(card, hosts)).ToArray();
            foreach (var job in jobs) runner.StartCoroutine(job.Run());
            while (jobs.Any(job => !job.Done)) yield return null;
            var failed = jobs.FirstOrDefault(job => job.Error != null);
            if (failed != null)
            {
                foreach (var job in jobs) job.Result.Release();
                throw new IOException(failed.Error);
            }
            foreach (var job in jobs) into.Add(job.Id, job.Result);
        }

        sealed class Job
        {
            public readonly string Id;
            readonly GachaRarity rarity;
            readonly string[] hosts;
            public readonly Card Result = new Card();
            public bool Done;
            public string Error;
            public Job(GachaCard card, string[] hosts) { Id = card.Id; rarity = card.Rarity; this.hosts = hosts; }

            public IEnumerator Run()
            {
                Error = "卡牌下载中断 " + Id;
                try
                {
                    long status = 0;
                    string message = null;
                    void Failed(long code, string error) { status = code; message = error; }
                    // ★2 的演出用 member_gacha 立绘；初始即特训的卡只有特训后卡面。
                    string[] arts = rarity == GachaRarity.Rarity2
                        ? new[] { "character/member_gacha/" + Id + "/normal" }
                        : new[] { "character/member/" + Id + "/card_normal", "character/member/" + Id + "/card_after_training" };
                    for (int i = 0; i < arts.Length; i++)
                    {
                        yield return FetchImage(arts[i], texture => Result.Art = texture, Failed);
                        Result.AfterTrainingOnly = i == 1;
                        if (Result.Art || status != 404) break;
                    }
                    if (!Result.Art)
                    {
                        Error = "卡面下载失败 " + Id + " HTTP " + status + ": " + message;
                        yield break;
                    }
                    Result.Art.wrapMode = TextureWrapMode.Clamp;
                    // 结算优先用与演出一致的横版卡面。仅在 404 时换另一版，缺图则由结算页裁切演出卡面。
                    string small = "character/member_small/" + Id + "/";
                    bool trained = Result.AfterTrainingOnly;
                    for (int i = 0; i < 2; i++)
                    {
                        yield return FetchImage(small + (trained ? "card_after_training" : "card_normal"), texture => Result.Thumbnail = texture, Failed);
                        if (Result.Thumbnail || status != 404) break;
                        trained = !trained;
                    }
                    if (Result.Thumbnail) Result.Thumbnail.wrapMode = TextureWrapMode.Clamp;
                    else Debug.LogWarning("GACHA_THUMBNAIL_DOWNLOAD_FAILED " + Id + " HTTP " + status + ": " + message);
                    // 原版 ★2 不播获得语音。
                    if (rarity == GachaRarity.Rarity2)
                    {
                        Error = null;
                        yield break;
                    }
                    yield return Fetch("sound/gacha/get_voice/" + Id + "/" + Id + ".mp3", hosts,
                        url => UnityWebRequestMultimedia.GetAudioClip(url, AudioType.MPEG),
                        request => Result.Voice = DownloadHandlerAudioClip.GetContent(request),
                        (code, error) => { if (code != 404) Debug.LogWarning("GACHA_VOICE_DOWNLOAD_FAILED " + Id + " HTTP " + code + ": " + error); });
                    Error = null;
                }
                finally { Done = true; }
            }

            // 演出和结算共用资源线路。WebGL 用浏览器解码并缓存 WebP；编辑器和桌面用 PNG。
            IEnumerator FetchImage(string path, Action<Texture2D> success, Action<long, string> fail)
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                return FetchWebImage(path + ".webp", hosts, success, fail);
#else
                return Fetch(path + ".png", hosts, url => UnityWebRequestTexture.GetTexture(url, true),
                    request => success(DownloadHandlerTexture.GetContent(request)), fail);
#endif
            }
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        static IEnumerator FetchWebImage(string path, string[] hosts, Action<Texture2D> success, Action<long, string> fail)
        {
            int handle = SekaiGachaStartImageLoad(path, string.Join(",", hosts));
            if (handle <= 0)
            {
                fail(0, "image_loader_unavailable");
                yield break;
            }
            try
            {
                while (true)
                {
                    int state = SekaiGachaPollImageLoad(handle, out int width, out int height, out int status, out IntPtr pixelsPtr, out int pixelsLen);
                    if (state == 0)
                    {
                        yield return null;
                        continue;
                    }
                    if (state > 0 && pixelsPtr != IntPtr.Zero && width > 0 && height > 0 && (long)width * height * 4L == pixelsLen)
                    {
                        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
                        try
                        {
                            texture.LoadRawTextureData(pixelsPtr, pixelsLen);
                            texture.Apply(false, true);
                            success(texture);
                        }
                        catch (Exception exception)
                        {
                            UnityEngine.Object.Destroy(texture);
                            fail(status, exception.Message);
                        }
                    }
                    else
                    {
                        string error = SekaiGachaGetImageError(handle);
                        fail(status, string.IsNullOrEmpty(error) ? "image_load_failed" : error);
                    }
                    yield break;
                }
            }
            finally
            {
                SekaiGachaReleaseImageLoad(handle);
            }
        }
#endif

        static IEnumerator Fetch(string path, string[] hosts, Func<string, UnityWebRequest> create, Action<UnityWebRequest> success, Action<long, string> fail)
        {
            long code = 0;
            string error = null;
            foreach (string host in hosts)
            {
                using (var request = create(host + "/sekai-" + Region + "-assets/" + path))
                {
                    Identify(request);
                    request.timeout = 60;
                    yield return request.SendWebRequest();
                    code = request.responseCode;
                    error = request.error;
                    bool done = false;
                    if (request.result == UnityWebRequest.Result.Success)
                    {
                        try { success(request); done = true; }
                        catch (Exception exception) { error = exception.Message; }
                    }
                    if (done) yield break;
                }
                if (code == 404) break;
            }
            fail(code, error);
        }

        static void Identify(UnityWebRequest request)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            request.SetRequestHeader("User-Agent", UserAgent);
#endif
        }
    }
}
