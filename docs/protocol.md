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

