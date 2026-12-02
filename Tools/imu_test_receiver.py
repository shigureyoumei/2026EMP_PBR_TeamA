"""
ESP32 からの UDP 姿勢データ（＋ボタン）を受信して表示する動作確認用スクリプト
標準ライブラリのみで動作します。

使い方:
    python imu_test_receiver.py                        # IMUのみのデバイス（ポート9000）
    python imu_test_receiver.py --port 9002            # IMU+ボタンのデバイス（ポート9002）
    python imu_test_receiver.py --device 192.168.1.50  # ESP32 の IP を直接指定
    python imu_test_receiver.py --log imu_log.csv      # 受信データを CSV に保存
Ctrl+C で終了。

受信フォーマット:
    IMUのみ    : id,seq,t_ms,qw,qx,qy,qz
    IMU+ボタン : id,seq,t_ms,qw,qx,qy,qz,btn,presses
"""
import argparse
import math
import socket
import time


def quat_to_euler_deg(w, x, y, z):
    roll = math.degrees(math.atan2(2 * (w * x + y * z), 1 - 2 * (x * x + y * y)))
    sinp = max(-1.0, min(1.0, 2 * (w * y - z * x)))
    pitch = math.degrees(math.asin(sinp))
    yaw = math.degrees(math.atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z)))
    return roll, pitch, yaw


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=9000, help="PC側の受信ポート（デバイスの DATA_PORT）")
    ap.add_argument("--ctrl-port", type=int, default=9001, help="ESP32側の制御ポート")
    ap.add_argument("--device", default="", help="ESP32のIP（省略時はブロードキャスト）")
    ap.add_argument("--log", default="", help="CSVの保存先")
    args = ap.parse_args()

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
    sock.bind(("", args.port))
    sock.settimeout(0.2)

    log = open(args.log, "w", encoding="utf-8") if args.log else None
    if log:
        log.write("pc_time,id,seq,t_ms,qw,qx,qy,qz,btn,presses\n")

    sender = None
    last_hello = 0.0
    last_print = 0.0
    count = 0
    lost = 0
    last_seq = None
    last_presses = None
    btn = None
    rate_t0 = time.time()
    rate = 0.0

    print(f"UDP {args.port} で受信待機中 ... (Ctrl+C で終了)")
    try:
        while True:
            now = time.time()
            if now - last_hello > 1.0:
                dest = args.device or (sender if sender else "255.255.255.255")
                try:
                    sock.sendto(b"HELLO", (dest, args.ctrl_port))
                except OSError as e:
                    print("HELLO送信失敗:", e)
                last_hello = now

            try:
                data, addr = sock.recvfrom(256)
            except socket.timeout:
                continue
            except ConnectionResetError:
                continue

            f = data.decode("ascii", errors="ignore").strip().split(",")
            if len(f) < 7:
                continue
            try:
                dev_id = f[0]
                seq = int(f[1])
                t_ms = int(f[2])
                w, x, y, z = map(float, f[3:7])
                has_btn = len(f) >= 9
                new_btn = int(f[7]) if has_btn else None
                presses = int(f[8]) if has_btn else None
            except ValueError:
                continue

            if sender != addr[0]:
                sender = addr[0]
                print(f"受信開始: {dev_id} ({sender})")
            if last_seq is not None and 1 < seq - last_seq < 10000:
                lost += seq - last_seq - 1
            last_seq = seq
            count += 1

            if has_btn:
                if last_presses is not None and presses > last_presses:
                    print(f"\n*** ボタン押下 (累計 {presses} 回) ***")
                elif btn == 1 and new_btn == 0:
                    print("\n--- ボタン解放 ---")
                last_presses = presses
                btn = new_btn

            if log:
                log.write(f"{now:.6f},{dev_id},{seq},{t_ms},{w},{x},{y},{z},"
                          f"{'' if new_btn is None else new_btn},{'' if presses is None else presses}\n")

            if now - rate_t0 >= 1.0:
                rate = count / (now - rate_t0)
                count = 0
                rate_t0 = now

            if now - last_print > 0.1:
                r, p, yw = quat_to_euler_deg(w, x, y, z)
                btn_txt = f"  btn {new_btn}" if has_btn else ""
                print(f"\r[{dev_id}] roll {r:7.1f}  pitch {p:7.1f}  yaw {yw:7.1f}{btn_txt}"
                      f"  | {rate:5.1f} Hz  lost {lost}   ", end="", flush=True)
                last_print = now
    except KeyboardInterrupt:
        print("\n終了")
    finally:
        if log:
            log.close()
        sock.close()


if __name__ == "__main__":
    main()
