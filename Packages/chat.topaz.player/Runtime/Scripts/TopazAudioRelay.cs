using UdonSharp;
using UnityEngine;

namespace TopazChat
{
    /// <summary>
    /// リバーブ版のPlayerで、配信の音を取り込んで出力用の AudioClip へ受け渡します。
    /// 動画プレイヤーの音声出力先（AudioSource と VRCAVProVideoSpeaker を持つ GameObject）に付けます。設定は TopazAudioRouter が行います。
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class TopazAudioRelay : UdonSharpBehaviour
    {
        // VRChat が値を入れる
        private float[] onAudioFilterReadData;
        private int onAudioFilterReadChannels;

        [System.NonSerialized] public AudioClip outputClip;
        [System.NonSerialized] public int clipLengthFrames;
        [System.NonSerialized] public AudioSource outputSource;
        [System.NonSerialized] public int bufferTargetFrames = 512;
        [System.NonSerialized] public int bufferMinFrames = 384;
        [System.NonSerialized] public int[] captureState;
        [System.NonSerialized] public float[] silenceBlock;

        // TopazAudioRouter だけが使う（_onAudioFilterRead では使わない）
        [System.NonSerialized] public AudioSource captureSource;
        [System.NonSerialized] public int clipStartCallCount;
        [System.NonSerialized] public int lastCheckedCallCount;
        [System.NonSerialized] public int stalledCheckCount;

        // captureState の添字
        public const int StateCallCount = 0;
        public const int StateWriteHead = 1;
        public const int StateChannels = 2;
        public const int StateBlockSamples = 3;
        public const int StateLength = 4;

        private const int MaxSilenceFillBlocks = 4;
        // ブロック内に範囲外（絶対値 > 4.0）や NaN・±Inf のサンプルが 1 つでもあれば、ブロック全体を無音にしてからクリップへ書く
        private const float HardLimit = 4.0f;

        public void _onAudioFilterRead()
        {
            var data = onAudioFilterReadData;
            if (data == null) return;
            var sampleCount = data.Length;
            var channels = onAudioFilterReadChannels;
            var state = captureState;
            if (state == null || state.Length < StateLength || channels <= 0 || sampleCount < channels)
            {
                System.Array.Clear(data, 0, sampleCount);
                return;
            }
            state[StateCallCount]++;
            var blockFrames = sampleCount / channels;
            state[StateBlockSamples] = sampleCount;
            state[StateChannels] = channels;

            var clip = outputClip;
            var clipFrames = clipLengthFrames;
            if (clip != null && clipFrames > blockFrames && clip.channels == channels)
            {
                float maxSample = Mathf.Max(data);
                float minSample = Mathf.Min(data);
                if (!(maxSample <= HardLimit && minSample >= -HardLimit) || System.Array.IndexOf(data, float.NaN) >= 0)
                {
                    System.Array.Clear(data, 0, sampleCount);
                }
                var writeHead = state[StateWriteHead];
                if (writeHead < 0 || writeHead >= clipFrames) writeHead = 0;
                var reader = outputSource;
                if (reader != null)
                {
                    var readHead = reader.timeSamples;
                    var bufferedFrames = writeHead - readHead;
                    if (bufferedFrames < 0) bufferedFrames += clipFrames;
                    var targetFrames = bufferTargetFrames;
                    if (bufferedFrames < bufferMinFrames || bufferedFrames > targetFrames + blockFrames)
                    {
                        // 範囲外の位置で SetData を呼ぶとクライアントが落ちるため、設定値が不正でもクリップの中に収める
                        var newWriteHead = (readHead + targetFrames) % clipFrames;
                        if (newWriteHead < 0) newWriteHead += clipFrames;
                        var skippedFrames = newWriteHead - writeHead;
                        if (skippedFrames < 0) skippedFrames += clipFrames;
                        if (skippedFrames > 0 && skippedFrames <= MaxSilenceFillBlocks * blockFrames)
                        {
                            var silence = silenceBlock;
                            if (silence != null && silence.Length == sampleCount)
                            {
                                var fillHead = writeHead;
                                var remainingFrames = skippedFrames;
                                while (remainingFrames > 0)
                                {
                                    clip.SetData(silence, fillHead);
                                    fillHead += blockFrames;
                                    if (fillHead >= clipFrames) fillHead -= clipFrames;
                                    remainingFrames -= blockFrames;
                                }
                            }
                        }
                        writeHead = newWriteHead;
                    }
                }
                // クリップの終わりをまたぐときは、SetData が残りをクリップの先頭へ折り返して書く（Unity のドキュメントどおり）
                clip.SetData(data, writeHead);
                writeHead += blockFrames;
                if (writeHead >= clipFrames) writeHead -= clipFrames;
                state[StateWriteHead] = writeHead;
            }
            System.Array.Clear(data, 0, sampleCount);
        }
    }
}
