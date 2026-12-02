# IMUデバイス連携（Unity側）— 4台構成

参加者2人がそれぞれ、**頭部装着デバイス（IMU）**と**ボタン付きデバイス（IMU＋ボタン）**を1台ずつ使います。合計4台のデバイスから、Wi-Fi（UDP）で送られてくる**姿勢**と**ボタン入力**をUnityで受け取るためのファイル一式と説明です。
人間の開発者とコーディングエージェント（Codex）の両方が読む前提で書いています。

---

## 1. ファイルと配置先

| ファイル | 配置先 | 必須 | 内容 |
|---|---|---|---|
| `ImuUdpReceiver.cs` | `Assets/Scripts/ImuDevice/` | ○ | 受信コンポーネント本体（**1台につき1つ**置く）。UDP受信、姿勢の座標変換、ボタンイベント |
| `README_IMU_DEVICE.md` | `Assets/Scripts/ImuDevice/` かリポジトリ直下 | ○ | この説明書 |
| `imu_device_simulator.py` | `Tools/`（**Assets の外**） | ○ | 実機なしでテストするためのシミュレータ。4台分を模擬する（Python 3、標準ライブラリのみ） |
| `ImuButtonExample.cs` | `Assets/Scripts/ImuDevice/` | － | 使用例。ボタンを押している間オブジェクトを緑にする |
| `imu_test_receiver.py` | `Tools/`（**Assets の外**） | － | Unityを使わずに実機の送信を確認するスクリプト |

- `.py` は Assets の中に置かない（Unityが不要なアセットとして取り込むため）。
- 外部パッケージは不要。Unity 2020.3 以降を想定。旧Input Managerと新Input Systemのどちらでも動く。

---

## 2. デバイス一覧（4台）

| 参加者 | 種類 | DEVICE_ID | PCの受信ポート |
|---|---|---|---|
| 参加者1 | 頭部装着（IMUのみ） | `IMU1` | **9000** |
| 参加者1 | ボタン付き（IMU＋ボタン） | `IMUBTN1` | **9002** |
| 参加者2 | 頭部装着（IMUのみ） | `IMU2` | **9004** |
| 参加者2 | ボタン付き（IMU＋ボタン） | `IMUBTN2` | **9006** |

- **ポートとIDの決め方:** それぞれのデバイスのファームウェア（ESP32のスケッチ）で決めている。この表を正しい値とし、Unity側の判断で番号を変えないこと。
- **Unityでの置き方:** `ImuUdpReceiver` を**4つ**置き、`listenPort` と `expectedDeviceId` をこの表のとおりに設定する。`expectedDeviceId` を入れておくと、デバイスの取り違えや書き込みミスがあったときに、インスペクタの `deviceId` に「（不一致）」と表示されて気づける。
- **制御コマンドのポート:** 4台とも共通の UDP 9001 番で受け付ける（3.2節）。

---

## 3. 通信プロトコル（ファームウェアと一致させる仕様）

### 3.1 デバイス → PC（姿勢データ）
- UDP、ASCII、1パケット1行、カンマ区切り、約100 Hz（1台あたり）
- 送信先: そのデバイスの受信ポート（2章の表）

```
頭部装着（IMUのみ） : id,seq,t_ms,qw,qx,qy,qz
ボタン付き          : id,seq,t_ms,qw,qx,qy,qz,btn,presses
```

| フィールド | 型 | 意味 |
|---|---|---|
| `id` | 文字列 | デバイス名（例 `IMU2`） |
| `seq` | uint | 連番。抜けた番号の数でパケットロスを数える |
| `t_ms` | uint | デバイス起動からの時間 [ms]（デバイス同士で時刻は揃っていない） |
| `qw,qx,qy,qz` | float | 姿勢のクォータニオン（**センサ座標系・右手系**。下の4章を参照） |
| `btn` | 0/1 | 現在ボタンが押されているか |
| `presses` | uint | 起動してからの押下の累計回数 |

- **ボタン変化時の送信:** ボタンが変化した瞬間にも、100 Hzの周期とは別にすぐ1パケット送る。
- **押下の判定方法:** UDPなのでパケットは落ちうる。押下は `btn` の変化ではなく、**`presses` の増加**で判定する。`ImuUdpReceiver` はこの方式で実装済み。

### 3.2 PC → デバイス（制御コマンド、UDPポート 9001、4台共通）
| コマンド | 意味 |
|---|---|
| `HELLO` | 送信先の登録。デバイスは送信元IPの、自分の受信ポートへデータを送り始める。**3秒途絶えると送信を止める**（`ImuUdpReceiver` が1秒ごとに自動送信する） |
| `CALIB` | ジャイロのゼロ点較正（約1.5秒）。センサを静止させて実行する |
| `LED,n` | ボタンのLEDの明るさを指定（0〜255）。`-1` で自動表示に戻す（ボタン付きデバイスのみ） |

- **HELLOの送り先:** デバイスのIPがわからない間は、ブロードキャスト（255.255.255.255）で送る。一度受信できたら、`ImuUdpReceiver` はそのデバイスへ直接送るようになる。
- **ブロードキャストは4台全部に届く:** ブロードキャストの `HELLO` は4台すべてが受け取るが、各デバイスは自分のポートにしか送らないので問題はない。
- **`CALIB` と `LED,n` の送り先:** これらは受信中のデバイス1台だけに送られる。まだ一度も受信していない状態で送ると、ブロードキャストになって**4台すべてに届く**。

---

## 4. 座標系

- **センサの向きの前提:** センサ（GY-521）を部品面を上にして水平に置き、基板の「X」矢印を前に向けた状態を基準にしている。
- **Unity座標への変換:** `ImuUdpReceiver.SensorToUnity()` で変換済み。受け取る `Rotation` はUnity座標系（左手系、Y上、Z前）の値。
  - センサ: X=前, Y=左, Z=上（右手系） → Unity: X=右, Y=上, Z=前
- **ヨーはずれていく:** MPU6050には地磁気センサがないため、ヨー（水平方向の向き）は時間とともにずれる。ピッチとロールは重力で補正されるのでずれない。
- **正面の取り直し:** `Recenter()` を呼ぶと、そのときの水平方向を正面（+Z）として取り直す。**デバイスごとに独立している**ので、参加者それぞれについて、各自が正面を向いた状態で呼ぶ。

---

## 5. `ImuUdpReceiver` の使い方

### 5.1 インスペクタの主な設定
| 項目 | 既定値 | 説明 |
|---|---|---|
| `listenPort` | 9000 | このデバイスの受信ポート（2章の表） |
| `expectedDeviceId` | 空 | 2章のDEVICE_IDを入れる（4台構成では入れることを推奨） |
| `deviceIp` | 空 | 空ならブロードキャストで探す。シミュレータを使うときは `127.0.0.1` |
| `target` | 自分 | 姿勢を反映するTransform |
| `applyRotation` | true | false にすると値の取得だけを行う（ゲーム側で自由に使う場合） |
| `smoothing` | 0 | 0＝平滑化なし（遅延が最小）。大きくすると滑らかになるが遅れる |
| `recenterOnFirstPacket` | true | 最初に受信したときの向きを正面にする |
| `enableKeyboardShortcuts` | true | R＝Recenter、C＝CALIB。**4つとも同じキーに反応するので、4台構成では全部 false にして、ゲーム側からメソッドを呼ぶ** |

### 5.2 公開API
```csharp
Quaternion Rotation      // ヨー補正後の姿勢（Unity座標系）。照準などにはこれを使う
Quaternion RawRotation   // ヨー補正前の姿勢
bool IsConnected         // 直近1秒以内に受信したか
bool HasButton           // ボタン付きデバイスか
string DeviceId

event Action ButtonDown;  // 押した瞬間（取りこぼした押下も1回ずつ通知）
event Action ButtonUp;    // 離した瞬間
UnityEvent onButtonDown, onButtonUp;  // インスペクタから登録できる版

bool GetButton();        // 押している間 true
bool GetButtonDown();    // 押したフレームだけ true
bool GetButtonUp();      // 離したフレームだけ true

void Recenter();                 // 今の水平方向を正面にする
void RequestGyroCalibration();   // CALIB を送る
void SetLed(int brightness);     // 0〜255、-1で自動
```

- **呼ばれるスレッド:** イベントは**メインスレッド**（`Update` の中）で呼ばれる。ハンドラの中でUnityのAPIを使ってよい。
- **実行順序:** `ImuUdpReceiver` は `[DefaultExecutionOrder(-100)]` で、ほかのスクリプトより先に `Update` する。そのため、ほかのスクリプトの `Update` の中で `GetButtonDown()` を調べても取りこぼさない。

### 5.3 使用例（参加者ごとに、頭部の向きで照準・ボタンで発射）
```csharp
using UnityEngine;

// 参加者1人分。シーンに2つ置き、参加者1と2の受信コンポーネントをそれぞれ割り当てる。
public class PlayerImuInput : MonoBehaviour
{
    [SerializeField] int playerIndex = 1;
    [SerializeField] ImuUdpReceiver head;    // 参加者1: 9000 / IMU1     参加者2: 9004 / IMU2
    [SerializeField] ImuUdpReceiver button;  // 参加者1: 9002 / IMUBTN1  参加者2: 9006 / IMUBTN2

    public bool Ready => head.IsConnected && button.IsConnected;
    public Vector3 AimDirection => head.Rotation * Vector3.forward;   // 頭部の正面方向

    void OnEnable()  { button.ButtonDown += Fire; }
    void OnDisable() { button.ButtonDown -= Fire; }

    void Fire()
    {
        // 参加者 playerIndex の網を AimDirection の方向に発射する
    }

    // 参加者が正面を向いた状態で呼ぶ（ラウンド開始時など）
    public void RecenterHead() => head.Recenter();
}
```

---

## 6. セットアップ手順

1. `ImuUdpReceiver.cs` を `Assets/Scripts/ImuDevice/` に置く。
2. シーンに空のGameObjectを4つ作り、それぞれに `ImuUdpReceiver` を追加する。名前は `IMU_P1_Head` / `IMU_P1_Button` / `IMU_P2_Head` / `IMU_P2_Button` のようにする。
3. 2章の表のとおりに `listenPort` と `expectedDeviceId` を設定し、4つとも `enableKeyboardShortcuts = false` にする。
4. 値だけを使う場合は `applyRotation = false` にする。
5. 再生すると `HELLO` が自動で送られ、受信が始まる。各コンポーネントのインスペクタで `connected` / `deviceId` / `packetsPerSecond`（約100）/ `lostPackets` を確認する。
6. Windowsで初回に出るファイアウォールのダイアログで、**プライベートネットワークを許可**する。

---

## 7. 実機なしでのテスト

```bash
python Tools/imu_device_simulator.py               # 4台分を模擬（9000 / 9002 / 9004 / 9006 に送信）
python Tools/imu_device_simulator.py --players 1   # 参加者1の2台だけ
python Tools/imu_device_simulator.py --drop 0.2    # 20%のパケットを捨てて、取りこぼし対策を確認
```
- Unity側は4つの `ImuUdpReceiver` すべてで `deviceIp = 127.0.0.1` にして再生する。
- **姿勢の動き:** ゆっくり左右に首を振り（±40°）、軽くうなずく（±15°）。参加者2は参加者1と**逆向き**に首を振るので、取り違えがあればすぐわかる。
- **ボタンの動き:** 3秒ごとに0.3秒押される。参加者2は1.5秒ずれて押される。
- `CALIB` と `LED,n` を受け取ると、シミュレータのコンソールに表示される。

---

## 8. 変更するときの約束（Codex向け）

- **パース処理と通信仕様は単独で変えない。** `TryParse()`、ポート番号、DEVICE_ID、コマンド文字列はESP32のファームウェアと対になっている。変える必要があるときは、ハードウェア担当と合わせて変更する。
- **`ImuUdpReceiver.cs` 本体は直接変えず、別のスクリプトから使う。** ゲームの処理は `PlayerImuInput` のような別スクリプトに書く。
- **1つのポートには1つの受信ソケットだけ。** `ImuUdpReceiver` は1台につき1つにし、4つのポートを1つのクラスでまとめて受信するように作り変えない。
- **受信スレッドからUnityのAPIを呼ばない。** 受信スレッドは値をロックして渡すだけにする。UnityのAPIは `Update` / イベントの中で使う。
- **`smoothing` は0のまま使う。** 頭部での照準は遅延に敏感なので、平滑化はできるだけ使わない。
- **ヨーのずれはRecenterで対処する。** 地磁気センサがないので、アルゴリズムでずれを完全になくすことはできない。`Recenter()` を呼ぶタイミング（ラウンド開始時など）を、参加者ごとに設計する。
- **`t_ms` で2台の時刻を比べない。** `t_ms` はデバイスごとの起動時間なので、2台を比べるときはPC側で受信した時刻を使う。

---

## 9. トラブルシューティング

| 症状 | 確認すること |
|---|---|
| `connected` が false のまま | PCとデバイスが同じ2.4 GHzのWi-Fiにつながっているか。ファイアウォールでUDPが許可されているか。`deviceIp` にデバイスのIPを直接入れると直ることがある |
| `deviceId` に「（不一致）」と出る | そのポートに、別のIDのデバイスが送ってきている。ファームウェアの DEVICE_ID / DATA_PORT の設定ミスなので、ハードウェア担当に連絡する |
| 1つのポートに2台分のデータが混ざる（`lostPackets` が異常に増える、姿勢が飛ぶ） | 2台に同じ DATA_PORT が書き込まれている。`expectedDeviceId` を設定すると、正しいほうだけを受け付ける |
| ポートを開けないというエラー | 同じポートを別の `ImuUdpReceiver` や `imu_test_receiver.py` が使っていないか |
| 回転の向きが逆、または軸が違う | センサの取り付け向きが4章の前提と合っているか。違う場合は `SensorToUnity()` の対応を変える（ハードウェア担当と相談） |
| 正面が少しずつずれる | ヨーのずれ。そのデバイスの `Recenter()` を呼ぶ |
| 静止しているのに回り続ける | センサを静止させて `RequestGyroCalibration()` を実行する |
