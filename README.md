# TopazChat Player 3.4.0

TopazChat の音声・映像を、1 秒程度の低遅延で VRChat ワールド内で再生するプレイヤーです。

- PC / Quest 両対応です（Quest は 3〜5 秒程度の遅延）
- 個人利用は無償です。法人利用はご相談ください
- Booth: https://booth.pm/ja/items/1752066

## 設置方法

1. パッケージを入れる（どちらか一方だけ）
   - VCC: [Add to VCC](https://topazchat.github.io/topazchat-player/redirect.html) で追加するか、listing URL `https://topazchat.github.io/topazchat-player/index.json` を追加し、Manage Project から TopazChat Player を追加する
   - unitypackage: `TopazPlayer_3.4.0.unitypackage` をインポートする（3.3.1 からも上書きで更新できます）
2. Prefab をシーンに置く
   - 立体音響（左右のスピーカーの位置から聞こえる）: `TopazChat Player`
   - ステレオ（距離や向きで音量・定位が変わらない）: `TopazChat Player 2D`
   - リバーブ等の音声フィルタを使う場合は、それぞれのリバーブ版のPlayer
3. 置いた Prefab の `VideoPlayer` の `StreamURL`（既定 `rtspt://topaz.chat/live/StreamKey`）の `StreamKey` を任意の英数字に変える。これが配信時のストリームキーになります

## サンプルシーン

- VCC
  - `Packages/chat.topaz.player/Samples/TopazChat Player.unity`
  - `Packages/chat.topaz.player/Samples/TopazChat Player + Reverb Filter.unity`
- unitypackage
  - `Assets/TopazChat Player VRCSDK3/Samples/TopazChat Player.unity`
  - `Assets/TopazChat Player VRCSDK3/Samples/TopazChat Player + Reverb Filter.unity`

## 使い方

- 視聴者は World 音量を上げてください
- インスタンスに入ると自動で再生が始まります
- Resync: 押した人だけ再読み込みします（音が出ないときや遅延が気になるとき）
- Global Sync: インスタンスの全員が再読み込みします（配信を始めたとき）

## 配信方法

- 音声のみ: [TopazChat Streamer](https://tyounanmoti.booth.pm/items/1756789) にストリームキーを入れて配信する
- 映像付き（試験運用）: OBS などで配信する
  - サーバー: `rtmp://topaz.chat/live`
  - ストリームキー: プレイヤー中央に表示された文字列
  - ビットレート: 映像 2000 kbps 以下、音声 320 kbps 以下
  - 遅延を最短にする設定
    - フレームレート: 60 fps
    - エンコーダ: NVENC
    - プリセット: Max Performance
    - Profile: High
    - Look-ahead: OFF
    - 心理視覚チューニング: OFF
    - 最大 B フレーム: 0
- 一般サーバーの制約
  - 映像と音声で合計 3Mbps を超えると配信が切断される
  - 1 ストリームあたり視聴者 100 名まで
  - イベント等で制限解除が必要なときは、下記の連絡先へ問い合わせてください

## カンパについて

TopazChat のサーバー費用は作者のよしたかが負担しています。[PixivFANBOX](https://tyounanmoti.fanbox.cc/) で月額のカンパを募集しています。「TopazChatスタンダードスポンサー」以上の方のお名前は `SPONSORS.txt` に記載しています。

## 謝辞

以前利用していたサーバーソフトウェアの費用は VoxelKei (@VoxelKei) さんに負担していただきました。ありがとうございます。

## 連絡先

- X: よしたか (@tyounanmoti)
- mailto: tyounan.moti@gmail.com
- Discord サーバー: https://discord.com/invite/fCMcJ8A

## 変更履歴

- 旧バージョン: https://drive.google.com/drive/folders/1ffXUaiejE7xoE_IqGeIILFaDZYotWBuU?usp=sharing

### 3.4.0 (2026/12/06)

- リバーブ版のPlayerの音声の受け渡しをオーディオスレッド内で行う方式に変更し、フレームドロップ時の途切れ・ノイズを改善した
- リバーブ版のPlayerで、絶対値が 4.0 を超えるサンプルや NaN・Inf が 1 つでもあるブロックは全体を無音にし、爆音ノイズを抑制した
- すべてのプレハブの AudioSource で Bypass Reverb Zones を有効にし、ワールドのリバーブゾーンが配信音にかからないようにした
- 再生中に VRCAVProVideoSpeaker の AudioSource が止まったとき（AudioSettings.Reset やボイス数超過など）は、定期的に再開するようにした。動画が止まっているときや、ルータが作り直しているあいだは再開しない
- ステレオで聞こえる `TopazChat Player 2D` と `TopazChat Player 2D + Reverb Filter` を追加した（`TopazChat Player` と `TopazChat Player + Reverb Filter` はこれまでどおり立体音響）
- 再生が始まらないときや、エラーで配信が止まったときに、自動的に再接続し続けるよう変更した
- VCC（VRChat Creator Companion）で導入できるよう VPM パッケージに対応した
- Udon Graph で実装していた部分を UdonSharp へ移行し、使われなくなった Animator と旧 Udon Graph を削除した

### 3.3.1 (2022/10/24)

- `TopazChat Player + Reverb Filter.prefab` を使用時にフレームドロップが連続で発生すると、再生が不安定になり続ける不具合を修正
- README 更新

### 3.3.0 (2022/05/08)

- UdonSharp を必要なものに追加
- リバーブ等の音声フィルタを掛けられるプレハブ `TopazChat Player + Reverb Filter.prefab` を追加

### 3.2.0 (2021/06/26)

- 30 秒間の接続リトライ機能を追加
- 複数ストリームの再生を既存の不具合から削除。TopazPlayer のように youtube-dl.exe を使用しない場合はレートリミットが働かないため、意図した動作なのか canny にて問い合わせ中

### 3.1.0 (2021/05/29)

- ストリーム URL をインスペクタから設定するように変更
- Udon Behaviour の Sync Method を Manual に設定

### 3.0.0 (2021/01/22)

- VRChat SDK3 向けにターゲット変更

### 2.0.0

- 2019/12/30 最初のリリース
- 2020/07/08 README 更新。2 Mbps まで配信可能にした。既存 Player の置き換えは不要
- 2020/07/20 ヨーロッパ版パッケージになっていた不具合を修正（`rtspt://eu.topaz.chat/` を参照していたのを `rtspt://topaz.chat/` へ修正。2020/07/08 よりエンバグしていた）
- 2021/01/22 README 同梱
