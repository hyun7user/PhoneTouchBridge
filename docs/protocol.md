# STP1 wire protocol

모든 정수와 부동소수점 값은 little-endian입니다. TCP 스트림에서 프레임 길이는
헤더의 `contactCount`로 결정됩니다.

## Header (20 bytes)

| Offset | Type | Field |
|---:|---|---|
| 0 | u32 | magic `0x31505453` (`STP1`) |
| 4 | u8 | version, currently `1` |
| 5 | u8 | event type |
| 6 | u8 | changed Android pointer id |
| 7 | u8 | contact count |
| 8 | u32 | sequence |
| 12 | i64 | Android event time in nanoseconds |

Event types:

- `1`: DOWN. `changedId`만 새 접점이고 나머지는 UPDATE입니다.
- `2`: MOVE. 모든 접점이 UPDATE입니다.
- `3`: UP. `changedId`만 해제되고 나머지는 UPDATE입니다.
- `4`: CANCEL. 모든 접점을 취소합니다.
- `5`: HEARTBEAT. 정지 중인 모든 접점을 UPDATE합니다.

## Contact (16 bytes each)

| Offset | Type | Field |
|---:|---|---|
| 0 | u8 | Android pointer id |
| 1 | u8[3] | reserved |
| 4 | f32 | normalized X, range 0..1 |
| 8 | f32 | normalized Y, range 0..1 |
| 12 | f32 | normalized pressure, range 0..1 |

UP 프레임은 Android `MotionEvent`의 특성상 해제되는 접점을 포함합니다. Windows
브리지는 최종 좌표 UPDATE를 먼저 주입하고 같은 좌표로 UP을 주입합니다.


## PC → 폰: CFG1 (13 bytes)

PC는 같은 TCP 연결로 폰에 띠 설정을 보냅니다. 연결 직후 한 번, 설정이 바뀔 때마다 보냅니다.
이 메시지를 모르는 예전 폰 앱은 읽지 않고 무시합니다.

| Offset | Type | Field |
|---:|---|---|
| 0 | u32 | magic `0x31474643` (`CFG1`) |
| 4 | f32 | 터치를 무시하는 세로 띠 시작, 폰 너비 기준 0..1 |
| 8 | f32 | 띠 끝 (시작과 같으면 띠 없음) |
| 12 | u8 | `1`이면 폰이 띠를 잠깐 표시 |

폰은 번인을 막기 위해 띠를 계속 그리지 않고, 이 메시지를 받았을 때와 띠 안을 터치했을 때만 잠깐 표시한 뒤 사라지게 합니다.

## PC → 폰: HAP1 (5 bytes)

"게임 진동을 폰으로 전달"을 켰을 때만 보냅니다. PC는 에뮬레이터의 `dumpsys vibrator_manager`
(Android 11 이하는 `dumpsys vibrator`)를 열어 둔 adb 셸 하나로 읽어 진동 여부를 판단합니다.

| Offset | Type | Field |
|---:|---|---|
| 0 | u32 | magic `0x31504148` (`HAP1`) |
| 4 | u8 | `1` 진동 시작/유지, `0` 정지 |

진동 중에는 PC가 400ms마다 `1`을 다시 보냅니다. 폰은 1초 동안 `1`을 받지 못하거나 연결이 끊기면
스스로 진동을 멈춥니다.
