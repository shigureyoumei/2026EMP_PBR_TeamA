// XIAO ESP32C3 + MPU6050（+ボタン）から UDP で送られる姿勢とボタン状態を受信する
//
// 使い方:
//   1. このファイルを Unity プロジェクトの Assets 内に置く
//   2. 回転させたい GameObject に追加する。デバイスごとに1つ追加し、listenPort をデバイスの DATA_PORT に合わせる
//        IMUのみのデバイス     : listenPort = 9000
//        IMU+ボタンのデバイス  : listenPort = 9002
//   3. 再生すると自動で ESP32 を探して（HELLO をブロードキャスト）受信を始める
//
//   キー操作（enableKeyboardShortcuts が有効なとき）:
//     R = 現在の向きを正面にする（ヨーのリセット）
//     C = ESP32 にジャイロ較正を依頼（センサを静止させて押す）
//
//   ボタンの受け取り方（3通り。どれを使ってもよい）:
//     a) インスペクタの On Button Down / On Button Up に処理を登録する
//     b) スクリプトから  receiver.ButtonDown += () => { ... };
//     c) Update() の中で receiver.GetButtonDown() / GetButton() / GetButtonUp() を調べる
//
// 受信フォーマット:
//   IMUのみ      : id,seq,t_ms,qw,qx,qy,qz
//   IMU+ボタン   : id,seq,t_ms,qw,qx,qy,qz,btn,presses

using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Events;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif
using Debug = UnityEngine.Debug;

// 他スクリプトの Update より先に実行し、同じフレームで GetButtonDown() などが正しく読めるようにする
[DefaultExecutionOrder(-100)]
public class ImuUdpReceiver : MonoBehaviour
{
    [Header("ネットワーク")]
    [Tooltip("PC側の受信ポート（ESP32の DATA_PORT と合わせる）")]
    [SerializeField] int listenPort = 9000;
    [Tooltip("ESP32側の制御ポート（ESP32の CTRL_PORT と合わせる）")]
    [SerializeField] int deviceControlPort = 9001;
    [Tooltip("ESP32のIPアドレス。空欄ならブロードキャストで自動検出")]
    [SerializeField] string deviceIp = "";
    [Tooltip("受け付けるデバイス名（DEVICE_ID）。空欄なら何でも受け付ける")]
    [SerializeField] string expectedDeviceId = "";
    [Tooltip("HELLO を送る間隔 [s]（ESP32側のタイムアウト3秒より短くする）")]
    [SerializeField] float helloInterval = 1f;

    [Header("姿勢の適用先")]
    [Tooltip("回転させる Transform。空欄ならこの GameObject")]
    [SerializeField] Transform target;
    [Tooltip("オフにすると姿勢を Transform に反映しない（値の取得だけ行う）")]
    [SerializeField] bool applyRotation = true;
    [Tooltip("0 = 平滑化なし（最小遅延）。大きいほど滑らかだが遅れる")]
    [SerializeField, Range(0f, 0.99f)] float smoothing = 0f;
    [Tooltip("最初の受信時に、その向きを正面にする")]
    [SerializeField] bool recenterOnFirstPacket = true;
    [Tooltip("R / C キーを有効にする（デバイスを複数使うときは1つだけ有効にするとよい）")]
    [SerializeField] bool enableKeyboardShortcuts = true;

    [Header("ボタンイベント")]
    public UnityEvent onButtonDown = new UnityEvent();
    public UnityEvent onButtonUp = new UnityEvent();

    [Header("状態（表示用）")]
    [SerializeField] bool connected;
    [SerializeField] string deviceId = "-";
    [SerializeField] string sourceAddress = "-";
    [SerializeField] float packetsPerSecond;
    [SerializeField] long lostPackets;
    [SerializeField] bool hasButton;
    [SerializeField] bool buttonHeld;
    [SerializeField] long totalPresses;

    /// <summary>ボタンが押された瞬間（取りこぼした押下も1回ずつ通知される）</summary>
    public event Action ButtonDown;
    /// <summary>ボタンが離された瞬間</summary>
    public event Action ButtonUp;

    /// <summary>Unity座標系に変換済みの姿勢（ヨー補正前）</summary>
    public Quaternion RawRotation { get; private set; } = Quaternion.identity;
    /// <summary>ヨー補正後の姿勢（target に適用される値）</summary>
    public Quaternion Rotation => yawOffset * RawRotation;
    public bool IsConnected => connected;
    public bool HasButton => hasButton;
    public string DeviceId => deviceId;

    /// <summary>ボタンが押されている間 true</summary>
    public bool GetButton() => buttonHeld;
    /// <summary>このフレームでボタンが押されたら true</summary>
    public bool GetButtonDown() => downFrame == Time.frameCount;
    /// <summary>このフレームでボタンが離されたら true</summary>
    public bool GetButtonUp() => upFrame == Time.frameCount;

    UdpClient socket;
    Thread thread;
    volatile bool running;
    readonly object sync = new object();
    readonly Stopwatch clock = Stopwatch.StartNew();

    // 受信スレッドと共有（sync で保護）
    Quaternion pendingRotation = Quaternion.identity;
    bool hasPending;
    bool hasEverReceived;
    uint lastSeq;
    long lost;
    int packetCounter;
    long lastReceiveMs = -100000;
    IPAddress lastSender;
    string lastDeviceId;
    bool packetHasButton;
    bool latestButtonState;
    bool hasPressBaseline;
    uint lastPressCount;
    int pendingPresses;           // まだメインスレッドへ通知していない押下回数

    // メインスレッドのみ
    Quaternion yawOffset = Quaternion.identity;
    bool needsInitialRecenter;
    bool receivedOnMain;
    float helloTimer;
    float rateTimer;
    int lastPacketCounter;
    int downFrame = -1;
    int upFrame = -1;
    float lastMismatchLog = -10f;

    void OnEnable()
    {
        if (target == null) target = transform;
        needsInitialRecenter = recenterOnFirstPacket;

        try
        {
            socket = new UdpClient(AddressFamily.InterNetwork);
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, listenPort));
            socket.EnableBroadcast = true;
            DisableIcmpConnectionReset(socket);
        }
        catch (Exception e)
        {
            Debug.LogError($"[ImuUdpReceiver] ポート {listenPort} を開けませんでした: {e.Message}");
            socket = null;
            enabled = false;
            return;
        }

        running = true;
        thread = new Thread(ReceiveLoop) { IsBackground = true, Name = $"ImuUdpReceiver:{listenPort}" };
        thread.Start();

        helloTimer = 0f;
        Debug.Log($"[ImuUdpReceiver] UDP {listenPort} で受信待機中");
    }

    void OnDisable()
    {
        running = false;
        try { socket?.Close(); } catch { }
        socket = null;
        if (thread != null && thread.IsAlive) thread.Join(200);
        thread = null;
    }

    void Update()
    {
        helloTimer -= Time.unscaledDeltaTime;
        if (helloTimer <= 0f)
        {
            helloTimer = helloInterval;
            SendCommand("HELLO");
        }

        bool fresh, btnState, btnAvailable;
        int presses;
        Quaternion q;
        IPAddress sender;
        string id;
        long lastMs;
        int count;
        lock (sync)
        {
            fresh = hasPending;
            q = pendingRotation;
            hasPending = false;
            presses = pendingPresses;
            pendingPresses = 0;
            btnState = latestButtonState;
            btnAvailable = packetHasButton;
            lostPackets = lost;
            lastMs = lastReceiveMs;
            sender = lastSender;
            id = lastDeviceId;
            count = packetCounter;
        }

        connected = clock.ElapsedMilliseconds - lastMs < 1000;
        if (sender != null) sourceAddress = sender.ToString();
        if (id != null) deviceId = id;
        hasButton = btnAvailable;

        if (fresh)
        {
            RawRotation = q;
            receivedOnMain = true;
            if (needsInitialRecenter)
            {
                needsInitialRecenter = false;
                Recenter();
            }
        }

        ProcessButton(presses, btnState);

        if (enableKeyboardShortcuts)
        {
            if (KeyPressedR()) Recenter();
            if (KeyPressedC()) RequestGyroCalibration();
        }

        if (applyRotation && target != null && receivedOnMain)
        {
            Quaternion goal = Rotation;
            if (smoothing > 0f)
            {
                float t = 1f - Mathf.Pow(smoothing, Time.unscaledDeltaTime * 60f);
                target.localRotation = Quaternion.Slerp(target.localRotation, goal, t);
            }
            else
            {
                target.localRotation = goal;
            }
        }

        rateTimer += Time.unscaledDeltaTime;
        if (rateTimer >= 1f)
        {
            packetsPerSecond = (count - lastPacketCounter) / rateTimer;
            lastPacketCounter = count;
            rateTimer = 0f;
        }
    }

    // 押下回数の増分と現在の状態から、Down/Up イベントを順番どおりに発生させる。
    // パケットが落ちて短い押下を見逃しても、押下回数が増えていれば Down→Up として通知する。
    void ProcessButton(int newPresses, bool stateNow)
    {
        for (int i = 0; i < newPresses; i++)
        {
            if (buttonHeld) FireUp();     // 前回の解放を取りこぼしていた
            FireDown();
        }
        if (buttonHeld && !stateNow) FireUp();
    }

    void FireDown()
    {
        buttonHeld = true;
        totalPresses++;
        downFrame = Time.frameCount;
        try { ButtonDown?.Invoke(); } catch (Exception e) { Debug.LogException(e); }
        onButtonDown?.Invoke();
    }

    void FireUp()
    {
        buttonHeld = false;
        upFrame = Time.frameCount;
        try { ButtonUp?.Invoke(); } catch (Exception e) { Debug.LogException(e); }
        onButtonUp?.Invoke();
    }

    /// <summary>現在の水平方向の向きを正面（Unityの+Z）にする。傾きはそのまま。</summary>
    public void Recenter()
    {
        Vector3 f = RawRotation * Vector3.forward;
        f.y = 0f;
        if (f.sqrMagnitude < 1e-4f) return;
        float yaw = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
        yawOffset = Quaternion.Euler(0f, -yaw, 0f);
    }

    /// <summary>ESP32 にジャイロ較正を依頼する（約1.5秒、センサを静止させておく）</summary>
    public void RequestGyroCalibration()
    {
        SendCommand("CALIB");
        Debug.Log($"[ImuUdpReceiver:{listenPort}] ジャイロ較正を依頼しました。センサを静止させてください。");
    }

    /// <summary>ボタンのLEDの明るさを指定する（0～255）。-1 で自動（ESP32側の表示）に戻す。</summary>
    public void SetLed(int brightness)
    {
        brightness = Mathf.Clamp(brightness, -1, 255);
        SendCommand("LED," + brightness.ToString(CultureInfo.InvariantCulture));
    }

    void SendCommand(string cmd)
    {
        if (socket == null) return;
        byte[] bytes = Encoding.ASCII.GetBytes(cmd);

        IPAddress dest;
        if (!string.IsNullOrWhiteSpace(deviceIp) && IPAddress.TryParse(deviceIp.Trim(), out IPAddress ip))
        {
            dest = ip;
        }
        else
        {
            IPAddress s;
            lock (sync) s = lastSender;
            // 一度つながったら相手に直接送り、途切れたらブロードキャストに戻す
            dest = (s != null && connected) ? s : IPAddress.Broadcast;
        }

        try
        {
            socket.Send(bytes, bytes.Length, new IPEndPoint(dest, deviceControlPort));
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[ImuUdpReceiver:{listenPort}] {cmd} の送信に失敗: {e.Message}");
        }
    }

    void ReceiveLoop()
    {
        IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (running)
        {
            try
            {
                byte[] data = socket.Receive(ref remote);
                if (!TryParse(data, out Packet p)) continue;

                string expected = expectedDeviceId;
                if (!string.IsNullOrEmpty(expected) && p.id != expected)
                {
                    lock (sync) lastDeviceId = p.id + "（不一致）";
                    continue;
                }

                lock (sync)
                {
                    if (hasEverReceived)
                    {
                        uint diff = unchecked(p.seq - lastSeq);
                        if (diff > 1 && diff < 10000) lost += diff - 1;
                    }
                    hasEverReceived = true;
                    lastSeq = p.seq;
                    pendingRotation = p.rotation;
                    hasPending = true;
                    packetCounter++;
                    lastReceiveMs = clock.ElapsedMilliseconds;
                    lastSender = remote.Address;
                    lastDeviceId = p.id;

                    packetHasButton = p.hasButton;
                    if (p.hasButton)
                    {
                        // 最初のパケット、またはESP32の再起動（回数が減った）では基準を取り直す
                        if (!hasPressBaseline || p.presses < lastPressCount)
                        {
                            hasPressBaseline = true;
                            lastPressCount = p.presses;
                        }
                        else if (p.presses > lastPressCount)
                        {
                            uint added = p.presses - lastPressCount;
                            pendingPresses += (int)Math.Min(added, 100u);
                            lastPressCount = p.presses;
                        }
                        latestButtonState = p.buttonState;
                    }
                }
            }
            catch (SocketException)
            {
                if (!running) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception e)
            {
                if (!running) break;
                Debug.LogWarning($"[ImuUdpReceiver:{listenPort}] 受信エラー: {e.Message}");
            }
        }
    }

    struct Packet
    {
        public string id;
        public uint seq;
        public Quaternion rotation;
        public bool hasButton;
        public bool buttonState;
        public uint presses;
    }

    static bool TryParse(byte[] data, out Packet p)
    {
        p = default;
        string[] f = Encoding.ASCII.GetString(data).Trim().Split(',');
        if (f.Length < 7) return false;

        var inv = CultureInfo.InvariantCulture;
        p.id = f[0];
        if (!uint.TryParse(f[1], NumberStyles.Integer, inv, out p.seq)) return false;
        if (!float.TryParse(f[3], NumberStyles.Float, inv, out float w)) return false;
        if (!float.TryParse(f[4], NumberStyles.Float, inv, out float x)) return false;
        if (!float.TryParse(f[5], NumberStyles.Float, inv, out float y)) return false;
        if (!float.TryParse(f[6], NumberStyles.Float, inv, out float z)) return false;
        p.rotation = SensorToUnity(w, x, y, z);

        if (f.Length >= 9
            && int.TryParse(f[7], NumberStyles.Integer, inv, out int btn)
            && uint.TryParse(f[8], NumberStyles.Integer, inv, out uint presses))
        {
            p.hasButton = true;
            p.buttonState = btn != 0;
            p.presses = presses;
        }
        return true;
    }

    /// <summary>
    /// センサ座標系（右手系）のクォータニオンを Unity 座標系（左手系）に変換する。
    /// 想定する取り付け: GY-521 を部品面を上にして水平に置き、基板の「X」矢印を前方に向ける。
    ///   センサ: X=前, Y=左, Z=上     Unity: X=右, Y=上, Z=前
    /// </summary>
    static Quaternion SensorToUnity(float w, float x, float y, float z)
    {
        return new Quaternion(y, -z, -x, w).normalized;
    }

    static void DisableIcmpConnectionReset(UdpClient c)
    {
        try
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            c.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch { /* Windows 以外では非対応 */ }
    }

    static bool KeyPressedR()
    {
#if ENABLE_INPUT_SYSTEM
        return Keyboard.current != null && Keyboard.current.rKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.R);
#endif
    }

    static bool KeyPressedC()
    {
#if ENABLE_INPUT_SYSTEM
        return Keyboard.current != null && Keyboard.current.cKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.C);
#endif
    }
}
