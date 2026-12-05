using UdonSharp;
using UnityEngine;
using VRC.SDK3.Video.Components.Base;

namespace TopazChat
{
    // U# はクラスの中に型を宣言できないため、クラスの外に置く
    internal enum TopazAudioRouterPhase
    {
        Idle,
        WaitClone,
        WaitCapture,
        WaitStart,
        Running,
    }

    /// <summary>
    /// リバーブ版のPlayerで、配信の音を outputs の AudioSource から鳴らします。
    /// outputs に付けた音声フィルタ（既定は AudioReverbFilter。ほかのフィルタにも差し替えられます）が、配信の音にかかります。
    /// VideoPlayer と同じ GameObject に置いてください。
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class TopazAudioRouter : UdonSharpBehaviour
    {
        [Header("プレイヤー")]
        [Tooltip("動画プレイヤー")]
        public BaseVRCVideoPlayer videoPlayer;

        [Header("取り込みと出力（同じ順番に並べる）")]
        [Tooltip("動画プレイヤーの音声出力先の AudioSource。フィルタは付けず、オフにもしないでください")]
        public AudioSource[] videoAudioSources;
        [Tooltip("音を鳴らす AudioSource。音声フィルタはこちらに付けます")]
        public AudioSource[] outputs;

        [Header("バッファ")]
        [Tooltip("ためておく音の量（フレーム）。大きいほど途切れにくいが、遅れが増える")]
        public int bufferTargetFrames = 512;
        [Tooltip("ためている音がこの量（フレーム）を下回ったら、ためておく量まで戻す。ためておく量以下にする")]
        public int bufferMinFrames = 384;

        private const int ClipFrames = 16384;
        private const float ClipStartTimeout = 0.5f;
        private const float DuplicateStartWindow = 0.5f;
        private const float ReenabledCloneDelay = 1f;
        private const int OutputStartCalls = 2;
        private const float CaptureWaitTimeout = 3f;
        private const float PlayerStatePollInterval = 1f;
        private const float StartupStepInterval = 0.05f;
        private const float DueTimeEpsilon = 0.05f;
        private const float MinRebuildInterval = 5f;
        private const float NeverTime = -100f;
        private const int StalledChecksToRebuild = 2;
        private const string ClipNamePrefix = "TopazAudio";

        private TopazAudioRouterPhase _phase;
        private float _phaseDeadline;
        private bool _pollScheduled;
        private float _pollDueTime;
        private bool _startupStepScheduled;
        private float _lastRebuildTime = NeverTime;
        private float _lastBeginTime = NeverTime;
        private bool _wasPlaying;
        private bool _captureRetried;

        private int _outputCount;
        private GameObject[] _clones;              // 出力ごとの複製。null なら複製していない
        private TopazAudioRelay[] _relays;     // 複製の TopazAudioRelay
        private AudioClip[] _ownClips;          // 出力ごとに、自分で作った AudioClip。null なら作っていない
        private bool _initialized;

        private void Init()
        {
            if (_initialized) return;
            _initialized = true;
            _outputCount = videoAudioSources == null ? 0 : videoAudioSources.Length;
            if (outputs == null || outputs.Length < _outputCount) _outputCount = outputs == null ? 0 : outputs.Length;
            ClampBufferSettings();
            _clones = new GameObject[_outputCount];
            _relays = new TopazAudioRelay[_outputCount];
            _ownClips = new AudioClip[_outputCount];
            for (var i = 0; i < _outputCount; i++)
            {
                var output = outputs[i];
                if (output != null)
                {
                    output.playOnAwake = false;
                    output.loop = true;
                    output.pitch = 1f;
                }
            }
        }

        private void ClampBufferSettings()
        {
            var maxTargetFrames = ClipFrames / 2;
            if (bufferTargetFrames < 1) bufferTargetFrames = 1;
            if (bufferTargetFrames > maxTargetFrames) bufferTargetFrames = maxTargetFrames;
            if (bufferMinFrames < 0) bufferMinFrames = 0;
            if (bufferMinFrames > bufferTargetFrames) bufferMinFrames = bufferTargetFrames;
        }

        private void OnEnable()
        {
            Init();
            _phase = TopazAudioRouterPhase.Idle;
            _wasPlaying = false;
            SchedulePoll();
        }

        private void OnDisable()
        {
            Teardown();
            _phase = TopazAudioRouterPhase.Idle;
            _lastBeginTime = NeverTime;
            _pollScheduled = false;
            _startupStepScheduled = false;
        }

        public override void OnVideoStart()
        {
            BeginPlayback();
        }

        private void BeginPlayback()
        {
            Init();
            var now = Time.time;
            if (now - _lastBeginTime < DuplicateStartWindow) return;
            _lastBeginTime = now;
            _captureRetried = false;
            Rebuild();
        }

        private void Rebuild()
        {
            var sourceWasDisabled = AnyVideoAudioSourceDisabled();
            Teardown();
            _lastRebuildTime = Time.time;
            if (sourceWasDisabled)
            {
                _phase = TopazAudioRouterPhase.WaitClone;
                _phaseDeadline = Time.time + ReenabledCloneDelay;
            }
            else
            {
                CloneAll();
            }
            ScheduleStartupStep();
        }

        private bool AnyVideoAudioSourceDisabled()
        {
            for (var i = 0; i < _outputCount; i++)
            {
                if (!IsOutputWanted(i)) continue;
                var videoAudioSource = videoAudioSources[i];
                if (videoAudioSource != null && !videoAudioSource.enabled) return true;
            }
            return false;
        }

        private void Teardown()
        {
            if (!_initialized) return;
            for (var i = 0; i < _outputCount; i++)
            {
                // 音声スレッドが破棄したあとの AudioClip を使わないよう、先に Relay から外す
                var relay = _relays[i];
                if (relay != null) relay.outputClip = null;
                var output = outputs[i];
                if (output != null && output.isPlaying) output.Stop();
                if (_clones[i] != null) Destroy(_clones[i]);
                _clones[i] = null;
                _relays[i] = null;
                DestroyOwnClip(i);
                var videoAudioSource = videoAudioSources[i];
                if (videoAudioSource != null) videoAudioSource.enabled = true;
            }
        }

        /// <summary>自分で作った AudioClip だけを破棄します。</summary>
        private void DestroyOwnClip(int i)
        {
            var clip = _ownClips[i];
            if (clip == null) return;
            _ownClips[i] = null;
            var output = outputs[i];
            if (output != null && output.clip == clip) output.clip = null;
            Destroy(clip);
        }

        private bool IsOutputWanted(int i)
        {
            var output = outputs[i];
            return output != null && videoAudioSources[i] != null && output.gameObject.activeInHierarchy && output.enabled;
        }

        private void CloneAll()
        {
            // 実行中にほかの Udon から設定を変えられても、範囲外の値を Relay に渡さない
            ClampBufferSettings();
            for (var i = 0; i < _outputCount; i++)
            {
                var videoAudioSource = videoAudioSources[i];
                if (!IsOutputWanted(i))
                {
                    // 使わない出力の音声出力先も止めておく（オンのままだと素の音が出る）
                    if (videoAudioSource != null) videoAudioSource.enabled = false;
                    continue;
                }
                if (!videoAudioSource.enabled) videoAudioSource.enabled = true;
                var clone = Instantiate(videoAudioSource.gameObject);
                // 元の AudioSource は Instantiate と同じフレームでオフにする
                videoAudioSource.enabled = false;
                clone.name = videoAudioSource.gameObject.name + " (relay)";
                var relay = clone.GetComponent<TopazAudioRelay>();
                var cloneSource = clone.GetComponent<AudioSource>();
                if (relay != null)
                {
                    relay.outputClip = null;
                    relay.clipLengthFrames = ClipFrames;
                    relay.outputSource = outputs[i];
                    relay.bufferTargetFrames = bufferTargetFrames;
                    relay.bufferMinFrames = bufferMinFrames;
                    relay.captureState = new int[TopazAudioRelay.StateLength];
                    relay.captureSource = cloneSource;
                    relay.lastCheckedCallCount = 0;
                    relay.stalledCheckCount = 0;
                }
                if (cloneSource != null && !cloneSource.isPlaying) cloneSource.Play();
                _clones[i] = clone;
                _relays[i] = relay;
            }
            _phase = TopazAudioRouterPhase.WaitCapture;
            _phaseDeadline = Time.time + CaptureWaitTimeout;
        }

        private void CreateClips()
        {
            var sampleRate = AudioSettings.outputSampleRate;
            for (var i = 0; i < _outputCount; i++)
            {
                var relay = _relays[i];
                if (relay == null) continue;
                var state = relay.captureState;
                var channels = state[TopazAudioRelay.StateChannels];
                var blockSamples = state[TopazAudioRelay.StateBlockSamples];
                if (channels <= 0 || blockSamples <= 0) continue;
                var clip = CreateClip(i, channels, sampleRate);
                state[TopazAudioRelay.StateWriteHead] = 0;
                relay.clipStartCallCount = state[TopazAudioRelay.StateCallCount];
                // 音声スレッドで配列を確保しないよう、無音で埋めるためのゼロ配列はここで用意する
                relay.silenceBlock = new float[blockSamples];
                relay.outputClip = clip;
                outputs[i].clip = clip;
            }
            _phase = TopazAudioRouterPhase.WaitStart;
            _phaseDeadline = Time.time + ClipStartTimeout;
        }

        /// <summary>出力用の AudioClip を作ります。Teardown で破棄するため、作ったものを覚えておきます。</summary>
        private AudioClip CreateClip(int i, int channels, int sampleRate)
        {
            DestroyOwnClip(i);
            var clip = AudioClip.Create(ClipNamePrefix + i, ClipFrames, channels, sampleRate, false);
            _ownClips[i] = clip;
            return clip;
        }

        private void StartOutput(int i)
        {
            var output = outputs[i];
            var relay = _relays[i];
            if (output == null || relay == null) return;
            var clip = relay.outputClip;
            if (clip == null) return;
            if (output.clip != clip) output.clip = clip;
            output.Play();
            var readPosition = (relay.captureState[TopazAudioRelay.StateWriteHead] - bufferTargetFrames) % ClipFrames;
            if (readPosition < 0) readPosition += ClipFrames;
            output.timeSamples = readPosition;
        }

        private void SchedulePoll()
        {
            if (_pollScheduled) return;
            _pollScheduled = true;
            _pollDueTime = Time.time + PlayerStatePollInterval;
            SendCustomEventDelayedSeconds(nameof(_PollPlayerState), PlayerStatePollInterval);
        }

        /// <summary>動画の再生状態の確認と、Running 中の点検を 1 秒ごとに行います。</summary>
        public void _PollPlayerState()
        {
            // 予約していないとき、予定より早く届いたとき（古い予約）は何もしない
            if (!_pollScheduled) return;
            var now = Time.time;
            if (now + DueTimeEpsilon < _pollDueTime) return;
            _pollScheduled = false;
            Init();
            FollowPlayerState();
            if (_phase == TopazAudioRouterPhase.Running) Check(now);
            SchedulePoll();
        }

        private void FollowPlayerState()
        {
            var playing = videoPlayer != null && videoPlayer.IsPlaying;
            if (playing && !_wasPlaying)
            {
                // OnVideoStart で始まっているときは、作り直さない
                if (_phase == TopazAudioRouterPhase.Idle) BeginPlayback();
            }
            else if (!playing && _wasPlaying)
            {
                Teardown();
                _phase = TopazAudioRouterPhase.Idle;
                _lastBeginTime = NeverTime;
            }
            _wasPlaying = playing;
        }

        private bool IsStartupPhase()
        {
            return _phase == TopazAudioRouterPhase.WaitClone
                || _phase == TopazAudioRouterPhase.WaitCapture
                || _phase == TopazAudioRouterPhase.WaitStart;
        }

        private void ScheduleStartupStep()
        {
            if (_startupStepScheduled || !IsStartupPhase()) return;
            _startupStepScheduled = true;
            SendCustomEventDelayedSeconds(nameof(_AdvanceStartup), StartupStepInterval);
        }

        /// <summary>再生を始めてから音が出るまでの待ち（WaitClone、WaitCapture、WaitStart）を進めます。</summary>
        public void _AdvanceStartup()
        {
            if (!_startupStepScheduled) return;
            _startupStepScheduled = false;
            var now = Time.time;

            if (_phase == TopazAudioRouterPhase.WaitClone)
            {
                if (now >= _phaseDeadline) CloneAll();
            }
            else if (_phase == TopazAudioRouterPhase.WaitCapture)
            {
                if (AllChannelsReported()) CreateClips();
                else if (!_captureRetried && now >= _phaseDeadline)
                {
                    // 作り直しは 1 回だけ。その後は音が届くか、次の再生開始まで待つ
                    _captureRetried = true;
                    Rebuild();
                }
            }
            else if (_phase == TopazAudioRouterPhase.WaitStart)
            {
                if (AllClipsWritten() || now >= _phaseDeadline)
                {
                    for (var i = 0; i < _outputCount; i++) StartOutput(i);
                    _phase = TopazAudioRouterPhase.Running;
                }
            }
            ScheduleStartupStep();
        }

        private bool AllChannelsReported()
        {
            var ready = true;
            for (var i = 0; i < _outputCount; i++)
            {
                if (_clones[i] == null) continue;
                var relay = _relays[i];
                if (relay == null || relay.captureState[TopazAudioRelay.StateChannels] <= 0) ready = false;
            }
            return ready;
        }

        private bool AllClipsWritten()
        {
            var written = true;
            for (var i = 0; i < _outputCount; i++)
            {
                var relay = _relays[i];
                if (relay == null || relay.outputClip == null) continue;
                if (relay.captureState[TopazAudioRelay.StateCallCount] - relay.clipStartCallCount < OutputStartCalls) written = false;
            }
            return written;
        }

        private void Check(float now)
        {
            var rebuild = false;
            for (var i = 0; i < _outputCount; i++)
            {
                if (CheckOutput(i)) rebuild = true;
            }

            if (rebuild)
            {
                if (now - _lastRebuildTime >= MinRebuildInterval) Rebuild();
            }
        }

        /// <summary>作り直しが必要なら true を返します。</summary>
        private bool CheckOutput(int i)
        {
            if (_clones[i] == null)
            {
                return IsOutputWanted(i);
            }
            var relay = _relays[i];
            if (relay == null) return true;
            var clip = relay.outputClip;
            if (clip == null || clip.samples == 0) return true;
            var state = relay.captureState;
            if (state[TopazAudioRelay.StateChannels] != clip.channels)
            {
                // チャンネル数が変わると Relay はクリップに書けない。作り直すまで古いループを鳴らさないよう、出力を止める
                var mismatchedOutput = outputs[i];
                if (mismatchedOutput != null && mismatchedOutput.isPlaying) mismatchedOutput.Stop();
                return true;
            }

            var callCount = state[TopazAudioRelay.StateCallCount];
            if (callCount == relay.lastCheckedCallCount) relay.stalledCheckCount++;
            else relay.stalledCheckCount = 0;
            relay.lastCheckedCallCount = callCount;

            var output = outputs[i];
            if (output == null) return true;
            if (relay.stalledCheckCount >= StalledChecksToRebuild)
            {
                // 取り込みが止まったまま（AudioSettings.Reset など）。古いループを鳴らさないよう出力を止めて作り直す。
                if (output.isPlaying) output.Stop();
                return true;
            }
            // 再生中にソースが止まったとき（ボイス数超過でカリングされた、Reset 後など）は再開する。
            // Check は Running 中 1 秒ごとだけ。FollowPlayerState が動画停止・一時停止で Teardown したあとはここに来ない。
            // 作り直し中（_phase != Running）も Check は走らない。
            var captureSource = relay.captureSource;
            if (captureSource != null && captureSource.gameObject.activeInHierarchy && captureSource.enabled && !captureSource.isPlaying)
            {
                captureSource.Play();
            }
            if (output.gameObject.activeInHierarchy && output.enabled && !output.isPlaying)
            {
                StartOutput(i);
            }
            return false;
        }
    }
}
