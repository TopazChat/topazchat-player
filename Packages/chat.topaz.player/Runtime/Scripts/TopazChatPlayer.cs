using UdonSharp;
using UnityEngine;
using VRC.SDK3.Components.Video;
using VRC.SDK3.Video.Components.AVPro;
using VRC.SDK3.Video.Components.Base;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

namespace TopazChat
{
    /// <summary>
    /// TopazChat Player の本体です。配信を再生し、再生が始まらないときや、エラーや終了の通知で止まったときは自動で再接続します。
    ///  - 再接続は 20 秒後、30 秒後、その後は 60 秒ごとに続けます。インスタンスの全員が同時に接続しないよう、0〜5 秒のずれを足します。
    ///  - 再生中に通知なしで止まったときは再接続しません。Resync で再読み込みしてください。
    ///  - Resync はその人だけ、GlobalSync はインスタンスの全員が同期し直します。続けて押しても 10 秒に 1 回しか効きません。
    ///  - 再生中に、子の VRCAVProVideoSpeaker の AudioSource が止まっていたら、1 秒ごとに再開します。それ以外の AudioSource は触りません。リバーブ版で TopazAudioRouter が管理する AudioSource も対象外です。
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.NoVariableSync)]
    public class TopazChatPlayer : UdonSharpBehaviour
    {
        [Tooltip("配信の URL")]
        public VRCUrl StreamURL = new VRCUrl("rtspt://topaz.chat/live/StreamKey");
        [Tooltip("配信を再生する動画プレイヤー")]
        public BaseVRCVideoPlayer VideoPlayer;

        private const float FirstTimeout = 20f;         // 最初の読み込みを待つ時間。エラー後 1 回目の再試行までの時間
        private const float SecondTimeout = 30f;
        private const float RepeatInterval = 60f;
        private const float MaxJitter = 5f;
        private const float ResyncCooldown = 10f;
        private const float RateLimitInterval = 5.1f;   // VRChat では URL の読み込みは 5 秒に 1 回まで
        private const float VideoEndMinPlayTime = 10f;  // 再生開始直後に届く OnVideoEnd は無視する
        private const float DueTimeEpsilon = 0.05f;
        private const float MinTimerWait = 0.01f;
        private const float NeverTime = -100f;
        private const float SpeakerCheckInterval = 1f;
        private const float SpeakerCheckDuplicateWindow = 0.5f;

        private bool _active;                    // 自動再接続が有効か
        private bool _playing;                   // いまの読み込みが再生まで進んだか
        private bool _firstPlayPending;
        private int _failedAttempts;
        private float _lastLoadTime = NeverTime;
        private float _playStartTime;
        private float _lastResyncTime = NeverTime;
        private float _lastGlobalSyncTime = NeverTime;

        // 有効なタイマーは _armedGeneration == _timerGeneration のものだけ
        private int _timerGeneration;
        private int _armedGeneration = -1;
        private float _timerDueTime;
        private bool _timerIsRetryLoad;

        private AudioSource[] _speakers;
        private bool _speakerWatching;
        private bool _speakerCheckScheduled;
        private float _lastSpeakerCheckTime = NeverTime;

        private void Start()
        {
            CollectSpeakers();
            Resync();
        }

        /// <summary>自分だけ同期し直します。</summary>
        public void Resync()
        {
            var now = Time.time;
            if (now - _lastResyncTime < ResyncCooldown)
            {
                return;
            }
            _lastResyncTime = now;
            _active = true;
            _playing = false;
            _failedAttempts = 0;
            CancelTimer();
            Stop();
            _firstPlayPending = true;
            SendCustomEventDelayedFrames(nameof(_ResyncFirstPlay), 1);
        }

        /// <summary>インスタンスの全員が同期し直します。</summary>
        public void GlobalSync()
        {
            var now = Time.time;
            if (now - _lastGlobalSyncTime < ResyncCooldown) return;
            _lastGlobalSyncTime = now;
            SendCustomNetworkEvent(NetworkEventTarget.All, nameof(Resync));
        }

        public void Stop()
        {
            _speakerWatching = false;
            if (VideoPlayer != null) VideoPlayer.Stop();
        }

        public void Play()
        {
            if (VideoPlayer != null) VideoPlayer.PlayURL(StreamURL);
        }

        public void _ResyncFirstPlay()
        {
            if (!_firstPlayPending) return;
            _firstPlayPending = false;
            if (!_active) return;
            if (Time.time < _lastLoadTime + RateLimitInterval)
            {
                ArmTimer(Time.time, true);
                return;
            }
            Load();
            ArmTimer(Time.time + TimeoutFor(_failedAttempts) + Jitter(), false);
        }

        public void _ReconnectTimer()
        {
            if (_armedGeneration != _timerGeneration) return;
            var now = Time.time;
            if (now + DueTimeEpsilon < _timerDueTime)
            {
                // 予定より早く届いたら、残りの時間で予約し直す
                var remaining = _timerDueTime - now;
                if (remaining < MinTimerWait) remaining = MinTimerWait;
                SendCustomEventDelayedSeconds(nameof(_ReconnectTimer), remaining);
                return;
            }
            _timerGeneration++;
            if (!_active || _playing) return;

            if (!_timerIsRetryLoad) _failedAttempts++;
            Load();
            ArmTimer(now + TimeoutFor(_failedAttempts) + Jitter(), false);
        }

        public override void OnVideoStart()
        {
            _playing = true;
            _failedAttempts = 0;
            _playStartTime = Time.time;
            CancelTimer();
            StartSpeakerWatch();
        }

        public override void OnVideoError(VideoError videoError)
        {
            _speakerWatching = false;
            if (!_active) return;
            if (videoError == VideoError.AccessDenied)
            {
                _active = false;
                CancelTimer();
                return;
            }
            _playing = false;
            var now = Time.time;
            if (videoError == VideoError.RateLimited)
            {
                ArmTimer(now + FirstTimeout + Jitter(), true);
                return;
            }
            HandleLoadFailure(now);
        }

        public override void OnVideoEnd()
        {
            if (!_active || !_playing)
            {
                _speakerWatching = false;
                return;
            }
            var now = Time.time;
            if (now - _playStartTime < VideoEndMinPlayTime) return;
            _playing = false;
            _speakerWatching = false;
            HandleLoadFailure(now);
        }

        private void OnEnable()
        {
            // 再生中にオフからオンに戻ったときは OnVideoStart が来ないので、見張りを予約し直す
            if (_speakerWatching) ScheduleSpeakerCheck();
        }

        private void OnDisable()
        {
            _active = false;
            _firstPlayPending = false;
            _speakerCheckScheduled = false;
            CancelTimer();
        }

        public void _CheckSpeakers()
        {
            var now = Time.time;
            if (now - _lastSpeakerCheckTime < SpeakerCheckDuplicateWindow) return;
            _lastSpeakerCheckTime = now;
            _speakerCheckScheduled = false;
            if (!_speakerWatching) return;
            // オンに戻った直後や一時停止中は IsPlaying が false なので、再開はせずに見張りだけ続ける
            if (VideoPlayer != null && VideoPlayer.IsPlaying)
            {
                for (var index = 0; index < _speakers.Length; index++)
                {
                    var speaker = _speakers[index];
                    if (speaker != null && speaker.gameObject.activeInHierarchy && speaker.enabled && !speaker.isPlaying)
                    {
                        speaker.Play();
                    }
                }
            }
            ScheduleSpeakerCheck();
        }

        private void CollectSpeakers()
        {
            var router = GetComponentInChildren<TopazAudioRouter>(true);
            if (router == null) router = GetComponentInParent<TopazAudioRouter>(true);
            var speakerComponents = GetComponentsInChildren(typeof(VRCAVProVideoSpeaker), true);
            var found = new AudioSource[speakerComponents.Length];
            var count = 0;
            for (var index = 0; index < speakerComponents.Length; index++)
            {
                var audioSource = speakerComponents[index].GetComponent<AudioSource>();
                if (audioSource == null || IsManagedByRouter(router, audioSource)) continue;
                found[count] = audioSource;
                count++;
            }
            _speakers = new AudioSource[count];
            System.Array.Copy(found, _speakers, count);
        }

        private bool IsManagedByRouter(TopazAudioRouter router, AudioSource audioSource)
        {
            if (router == null) return false;
            if (ContainsSource(router.videoAudioSources, audioSource)) return true;
            return ContainsSource(router.outputs, audioSource);
        }

        private bool ContainsSource(AudioSource[] sources, AudioSource audioSource)
        {
            if (sources == null) return false;
            for (var index = 0; index < sources.Length; index++)
            {
                if (sources[index] == audioSource) return true;
            }
            return false;
        }

        private void StartSpeakerWatch()
        {
            _speakerWatching = true;
            ScheduleSpeakerCheck();
        }

        private void ScheduleSpeakerCheck()
        {
            if (_speakerCheckScheduled || _speakers == null || _speakers.Length == 0) return;
            _speakerCheckScheduled = true;
            SendCustomEventDelayedSeconds(nameof(_CheckSpeakers), SpeakerCheckInterval);
        }

        private void HandleLoadFailure(float now)
        {
            var due = now + FirstTimeout;
            if (_failedAttempts > 0)
            {
                var cadenceDue = _lastLoadTime + TimeoutFor(_failedAttempts);
                if (cadenceDue > due) due = cadenceDue;
            }
            _failedAttempts++;
            ArmTimer(due + Jitter(), true);
        }

        private float TimeoutFor(int failedAttempts)
        {
            if (failedAttempts <= 0) return FirstTimeout;
            if (failedAttempts == 1) return SecondTimeout;
            return RepeatInterval;
        }

        private void Load()
        {
            _lastLoadTime = Time.time;
            Play();
        }

        private float Jitter()
        {
            return Random.Range(0f, MaxJitter);
        }

        private void ArmTimer(float due, bool retryLoad)
        {
            var now = Time.time;
            var earliestAllowed = _lastLoadTime + RateLimitInterval;
            if (due < earliestAllowed) due = earliestAllowed;
            _timerGeneration++;
            _armedGeneration = _timerGeneration;
            _timerDueTime = due;
            _timerIsRetryLoad = retryLoad;
            var wait = due - now;
            if (wait < MinTimerWait) wait = MinTimerWait;
            SendCustomEventDelayedSeconds(nameof(_ReconnectTimer), wait);
        }

        private void CancelTimer()
        {
            _timerGeneration++;
        }
    }
}
