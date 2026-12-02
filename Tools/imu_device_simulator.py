"""
IMUデバイス（XIAO ESP32C3）の送信を模擬するシミュレータ。実機なしでUnity側の動作確認ができる。
標準ライブラリのみ。1つのプロセスで最大4台分（参加者2人 × 頭部用・ボタン用）を模擬する。

使い方（Unityと同じPCで実行）:
    python imu_device_simulator.py                 # 4台分（IMU1, IMUBTN1, IMU2, IMUBTN2）
    python imu_device_simulator.py --players 1     # 参加者1の2台分だけ
    python imu_device_simulator.py --drop 0.2      # 20%のパケットを捨てる（取りこぼし対策の確認用）
    python imu_device_simulator.py --only button   # ボタン付きデバイスだけ模擬

Unity側は ImuUdpReceiver の Device Ip に 127.0.0.1 を入れて再生する
（空欄のブロードキャストでも届くことが多いが、環境によっては届かない）。

動作:
  - UDP 9001 で HELLO を待ち、送信元を宛先として登録（実機と同じ。3秒途絶えると停止）
  - IMU1    : "IMU1,seq,t_ms,qw,qx,qy,qz"                   を宛先の 9000 へ 100Hz（参加者1 頭部）
  - IMUBTN1 : "IMUBTN1,seq,t_ms,qw,qx,qy,qz,btn,presses"    を宛先の 9002 へ 100Hz（参加者1 ボタン）
  - IMU2    : 同上の形式で 9004 へ（参加者2 頭部）
  - IMUBTN2 : 同上の形式で 9006 へ（参加者2 ボタン）
  - ボタンは3秒ごとに0.3秒押される（参加者2は1.5秒ずらす。押下・解放の瞬間は即時にも送信）
  - 参加者2の姿勢は参加者1と逆向きに首を振る（どちらのデータか見分けるため）
  - CALIB / LED,n を受け取るとログに表示する
姿勢: ゆっくり左右に首を振り（ヨー ±40°）、軽くうなずく（ピッチ ±15°）動き。センサ座標系（X前, Y左, Z上, 右手系）。
"""
import argparse
import math
import random
import socket
import time

CTRL_PORT = 9001
# (参加者, 種類, DEVICE_ID, PC側の受信ポート) ※ファームウェアの設定と一致させる
DEVICE_TABLE = [
    (1, "imu", "IMU1", 9000),
    (1, "button", "IMUBTN1", 9002),
    (2, "imu", "IMU2", 9004),
    (2, "button", "IMUBTN2", 9006),
]


def euler_to_quat(roll, pitch, yaw):
    """ZYX（ヨー→ピッチ→ロール）の順。角度はラジアン。戻り値 (w, x, y, z)"""
    cr, sr = math.cos(roll / 2), math.sin(roll / 2)
    cp, sp = math.cos(pitch / 2), math.sin(pitch / 2)
    cy, sy = math.cos(yaw / 2), math.sin(yaw / 2)
    return (cr * cp * cy + sr * sp * sy,
            sr * cp * cy - cr * sp * sy,
            cr * sp * cy + sr * cp * sy,
            cr * cp * sy - sr * sp * cy)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--players", type=int, choices=[1, 2], default=2, help="模擬する参加者の人数")
    ap.add_argument("--only", choices=["imu", "button"], help="頭部用かボタン用の片方だけ模擬する")
    ap.add_argument("--drop", type=float, default=0.0, help="パケットを捨てる確率 (0-1)")
    ap.add_argument("--rate", type=float, default=100.0, help="送信周波数 [Hz]")
    args = ap.parse_args()

    devices = [dict(player=pl, id=did, port=port, button=(kind == "button"),
                    seq=0, pressed=False, presses=0)
               for pl, kind, did, port in DEVICE_TABLE
               if pl <= args.players and (args.only is None or args.only == kind)]
    for d in devices:
        print(f"模擬: 参加者{d['player']} {d['id']} → ポート {d['port']}")

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(("", CTRL_PORT))
    sock.setblocking(False)

    peer, last_hello = None, 0.0
    t0 = time.time()
    period = 1.0 / args.rate
    next_t = time.time()
    print(f"UDP {CTRL_PORT} で HELLO を待っています ... (Ctrl+C で終了)")

    def send(d, now):
        if peer is None or random.random() < args.drop:
            d["seq"] += 1  # 欠落しても連番は進む（実機と同じ）
            return
        t = now - t0
        sign = 1 if d["player"] == 1 else -1
        q = euler_to_quat(0.0,
                          math.radians(15) * math.sin(2 * math.pi * t / 4.0),
                          sign * math.radians(40) * math.sin(2 * math.pi * t / 8.0))
        msg = f"{d['id']},{d['seq']},{int(t * 1000)},{q[0]:.5f},{q[1]:.5f},{q[2]:.5f},{q[3]:.5f}"
        if d["button"]:
            msg += f",{1 if d['pressed'] else 0},{d['presses']}"
        sock.sendto(msg.encode("ascii"), (peer, d["port"]))
        d["seq"] += 1

    try:
        while True:
            now = time.time()
            # 制御コマンド
            while True:
                try:
                    data, addr = sock.recvfrom(64)
                except (BlockingIOError, ConnectionResetError):
                    break
                cmd = data.decode("ascii", errors="ignore").strip()
                if cmd.startswith("HELLO"):
                    if peer != addr[0]:
                        print(f"送信先を設定: {addr[0]}")
                    peer, last_hello = addr[0], now
                elif cmd.startswith("CALIB"):
                    print("CALIB を受信（実機ならジャイロ較正）")
                elif cmd.startswith("LED,"):
                    print(f"LED コマンドを受信: {cmd}")
            if peer and now - last_hello > 3.0:
                print("HELLO が途絶えたため送信を停止")
                peer = None

            # ボタン（3秒周期で0.3秒押す。参加者2は1.5秒ずらす）
            for d in devices:
                if not d["button"]:
                    continue
                phase = (now - t0 + (0.0 if d["player"] == 1 else 1.5)) % 3.0
                want = phase < 0.3
                if want != d["pressed"]:
                    d["pressed"] = want
                    if want:
                        d["presses"] += 1
                    print(f"{d['id']} ボタン {'押下' if want else '解放'} (累計 {d['presses']})")
                    send(d, now)  # 変化時は即時送信

            if now >= next_t:
                next_t += period
                if now - next_t > 0.1:
                    next_t = now + period
                for d in devices:
                    send(d, now)
            time.sleep(0.001)
    except KeyboardInterrupt:
        print("\n終了")
    finally:
        sock.close()


if __name__ == "__main__":
    main()
