# QHY focuser and filter wheel: serial protocols

Reference for two native drivers in `src/TianWen.Devices.Native/QHYCCD/`: `QHYFocuserDriver` (`IFocuserDriver`) for QHY's **Q-Focuser**,
the QFOC, standard and High Precision, and `QHYSerialControlledFilterWheelDriver` (`IFilterWheelDriver`) for a **QHYCFW3** filter wheel on its
own USB cable. The two devices share a maker and a baud rate, and nothing else. Neither driver needs ASCOM or QHY's SDK. A wheel on a camera's
4-pin cable is driven through the camera's SDK and is the last section.

> **Where the facts come from.** QHY publishes no protocol for the QFOC and one table for the wheel. What is below comes from that table
> (dated 2022-08-23), from QHY's own INDI driver of the focuser (`indi-qhy/qhy_focuser.cpp`) and INDI's of the wheel (`qhycfw3.cpp`), from
> INDIGO's drivers of both (`indigo_focuser_qhy.c`, `indigo_wheel_qhy.c`; its authors tested a standard Q-Focuser and a CFW3), from the
> measurements that AlpacaBridge's sources record (a High Precision QFOC with firmware 20231207 and a 7-slot CFW3 with firmware 20181114, autumn
> 2026) and from the owner's bench of 2026-10-22 on a focuser of that same model and firmware (#1761). They were read for facts; no code was taken.
>
> **TianWen's own drivers, as they are since 12.0, have run against stand-ins only.** What a bench must still show is under "Not measured yet"
> for each device.

## The focuser (QFOC)

### Serial parameters

| Parameter | Value |
|---|---|
| USB | CDC-ACM, `28e9:018a` (a GigaDevice GD32 controller; no bridge chip, so no USB serial number of the bridge's) |
| Baud rate, format | 9600, 8 data bits, no parity, 1 stop bit, no handshake |
| DTR, RTS | left low (see "Not measured yet") |
| Encoding | ASCII, JSON |

### Framing

- **Command:** one flat JSON object with the command's number, `{"cmd_id":6,"tar":-2000}`. Nothing follows it.
- **Reply:** one flat JSON object with the number of the command it answers, `{"idx":6}`. Nothing follows it either; the longest is about 80 bytes.
- **A read ends at `}`** (`ProbeFraming.BraceTerminated`). One reply can hold a `}` of its own: the handshake's `id` is the chip's 12 raw bytes, which
  is so in about one focuser of a hundred. What such a byte cut in two is put together again (`QfocConnection`).

**A reply can come one command late.** A controller with firmware 20231207 hands a reply over only with the next USB packet it is sent, and each packet
makes it send its latest reply again. So a plain "write, read" reads the answer to the command before, always. The newline is the way out: the
controller's parser skips it, but it is a packet. On some hosts the reply comes at once (INDIGO compares every reply's number and has no trouble; a
virtual machine's USB proxy that joins two writes into one packet hides it as well), so neither may be taken for granted.

`QfocConnection.ExchangeAsync` therefore sends the command, then a newline as a write of its own, and reads until a reply carries the command's number.
Where the same command is sent twice in a row the number cannot tell the two replies apart. So the connection remembers one thing, whether this
controller lags, which it learns from another command's reply ahead of the one asked for: if it does, the first reply with the right number is
held and the read goes on for one more. Where nothing follows, the held one was the answer and the controller does not lag; the silence after a telemetry
reply is no such sign, since the controller is quiet then in any case. When in doubt it reads on: a 200 ms wait costs less than a position that was true one
poll ago.

### Commands

| `cmd_id` | Arguments | Reply | Used |
|---|---|---|---|
| 1 | | `idx` 1, `id`, `version`, `bv` | handshake, probe |
| 2 | `dir`, `step` | `idx` 2 | no: a relative move |
| 3 | | `idx` 3; INDIGO takes a position (`idx` 5) as well | halt |
| 4 | | `idx` 4, `o_t`, `c_t`, `c_r`, `temp` | temperature |
| 5 | | `idx` 5, `pos` | position |
| 6 | `tar` | `idx` 6, **when the move is taken, not when it arrives** | move |
| 7 | `rev` | `idx` 7 | no: reverses the direction |
| 11 | `init_val` | `idx` 11 | no: sets the counter, which is the one place the position survives (#1761) |
| 12 | `force` (0, 1) | `idx` 12 | no: holding force |
| 13 | `speed` | `idx` 13 | 0 at connect |
| 16 | `ihold`, `irun` | `idx` 16 | no: motor currents |
| 19 | `pdn_d` | not from every firmware | no: power-down mode |

`{"idx":-1}` comes unasked when the controller has started again. A reply with a number nobody asked for is skipped.

The **speed** is smaller for faster: QHY's ASCOM driver sends 0 for normal and -2 for high, INDIGO 1 to 8, INDI 4 minus its own value. At 0 the owner's
moved 5,000 steps in 5.1 s and 2,000 in 2.0 s; AlpacaBridge's 32,000 in 39 s.

### What the replies carry

| Field | Meaning |
|---|---|
| `version` | The firmware's date, **a number**: `20231207` |
| `bv` | The board, **a number**: 108 is a standard focuser, 208 a High Precision one |
| `id` | The chip's unique id: raw bytes, JSON-escaped where they are control characters. Not used |
| `pos` | The step counter, signed. It is kept without power, over a replug and three power-downs (#1761), so it is trusted as it stands and never zeroed |
| `o_t` | The external probe, in thousandths of a degree Celsius. With none plugged in the input floats: -86,957 to -111,311 on one focuser, -105,846 on the owner's |
| `c_t` | The controller's chip, in thousandths of a degree. It read 4 °C under the room and is never given for the focuser's temperature (decided in #1761; as a value of its own it is #1762) |
| `c_r` | The supply, in tenths of a volt: 128 is 12.8 V, near 0 is USB power alone |
| `temp` | **Not a temperature.** It follows the supply and nothing else: about 153,000 at 12.8 V, 190,000 at 13.0 V, 248,000 at 13.2 V, with and without a probe (#1761) |

### What the controller does besides

- **It has no word for "moving".** A move is under way until the position is the target, and the position has to be asked.
- **It leaves its telemetry unanswered for about ten seconds after every move** (9.8 s after the command, twice, for moves of 6,400 steps), and
  answers its position throughout.
- **Half a second after each telemetry reply it sends a second, garbled one** (`{"idx":4,"temp":2147483648,...,"o_t":-2147483648,Q...:0}`) and hears
  nothing until then: what is written in between is taken up afterwards, and its reply waits for another packet. So the driver asks for the temperature
  once a second at most, and callers side by side share the reading.
- **Now and then it stops short of the target** (INDIGO's README: a firmware fault, "in very rare occasions").
- **Plugged into USB before it has its 12 V, it may take no data at all** until it is plugged in again.
- A `+` move goes inward or outward as the focuser is mounted: inward on the owner's Askar 80, 500 steps per mm.

### Connect handshake

1. The port is opened at 9600 baud. No settling time is needed.
2. `{"cmd_id":1}`, up to five times with 0.6 s each, since a port just opened may lose what is written first. No valid reply: the connect fails.
3. `{"cmd_id":13,"speed":0}`. A refusal is a warning in the log and the speed stays what it was.
4. `{"cmd_id":5}`. No valid reply: the connect fails.
5. `{"cmd_id":4}`, which may stay unanswered (another program may have moved the focuser a moment ago).

The log then has one line with the firmware, the board, the position, the probe's temperature and the supply.

### Mapping to `IFocuserDriver`

| Member | On the wire | Connected, and no valid reply |
|---|---|---|
| `GetPositionAsync` | 5 | `IOException` |
| `GetIsMovingAsync` | 5 while a move is under way, else nothing: `false` | `IOException`, never `false` |
| `GetTemperatureAsync` | 4, once a second at most; NaN with no probe. Within ten seconds of a movement nothing is asked and the last reading stands | `IOException` |
| `BeginMoveAsync` | 6; a target outside the travel is refused before anything is sent | `IOException`, and the move counts as under way, since it may be |
| `BeginHaltAsync` | 3 | `IOException`, and the move counts as under way still |
| `MinStep`, `MaxStep`, `MaxIncrement` | none: -1,000,000, 1,000,000, 1,000,000. The counter's range, not the drawtube's | |
| `BacklashStepsIn`, `BacklashStepsOut` | none: the device URI's, else -1 | |
| `StepSize`, temperature compensation | none: it has neither | |

Not connected, there is no position (`FocuserPositions.None`), no movement and no temperature (NaN), and a command throws a `QHYDriverException`.
Every reply is waited for 3 s at most, the telemetry's 1 s.

**When a move is over.** When the position is the target, or when it has not changed for ten seconds (`QHYFocuserDriver.StandsStillAfter`). The latter
is a warning in the log that names both places. A position that changed with no move of TianWen's in between is a warning as well, and is
taken as it is: the counter has not been seen to lose a place, and a focuser may have been moved by another program (#1761).

### Discovery

`QfocSerialProbe` (9600 baud, shared pass, 1,500 ms): the handshake, asked twice, 1.2 s where nobody answers. Any `idx` 1 with a `version` is a QFOC.
The device is `Focuser://QHYDevice/QFOC_<port>?port=serial:<port>&firmware=<date>`; the firmware is evidence and never identity
([`device-architecture.md`](device-architecture.md)). The controller's `id` would tell two focusers apart and is not read for that yet.

### The fake

`FakeQfocSerialDevice` (`TianWen.Lib.Tests`) answers one object to each command, with the handshake as firmware 20231207 sends it. `QfocLink` says when a
reply reaches the host: at once, at once and again with each packet, one command late, and one command late on a host that joins the command and the
newline. It can fall silent, take no writes, lose replies, leave the telemetry out, and be quiet after a telemetry reply until it sends the garbled one.
The motor does not move by itself: a test sets the position.

### Not measured yet

The bench for all of it is #2908.

- **The driver on a real focuser**: connect, a jog both ways, the position after each, the temperature with and without a probe, a halt in mid-move.
- **DTR.** The hosts known to work raise it when they open the port; TianWen leaves it low on Windows. If a QFOC takes commands there and never answers,
  try this first (`GeminiFocuserDevice` shows how a device's port is opened with it raised).
- **Whether a reply is late on Windows.** Both are covered; the log does not say which one it was.
- **The board starting again in mid-move**, from a dip in its supply. The counter would stand still, and the move would be over ten seconds later with
  the warning above.

### Until 12.0

The driver read `version` and `bv` as texts, which a number is not, so every handshake failed and no QFOC was found or connected. Behind that it took
`idx` 1 for "arrived" and never asked for the position after the connect, so a move would not have ended.

## The filter wheel (QHYCFW3)

### Serial parameters

| Parameter | Value |
|---|---|
| USB | a CP2102 bridge, `10c4:ea60`; an ATmega328P behind it |
| Baud rate, format | 9600, 8 data bits, no parity, 1 stop bit, no handshake |
| DTR | **raising it resets the wheel.** Left low on Windows. Linux raises it with every open |
| Encoding | ASCII, no terminators in either direction |
| Power | 780 mA over USB while it turns, by QHY's figure; under 100 mA with 12 V on its other socket |

**A button inside the case chooses who the wheel listens to.** Switched on, its light flashes red for USB and green for the 4-pin cable of a camera. In the
latter mode it takes every USB command and answers none, which looks like a dead port. The connect's refusal says so.

**After a reset or power-on it looks for its first slot for about 17 s.** It hears nothing meanwhile and then sends the character of the slot it stands at,
unasked.

### Commands

| Command | Reply | Meaning |
|---|---|---|
| `0` to `9`, `A` to `F` | the same character, **on arrival** | Turn to that slot, counted from 0, by the shorter way round; about a second for each slot |
| `VRS` | 8 characters | The firmware's date, `20181114` |
| `MXP` | 1 character | How many slots it has (below) |
| `NOW` | 1 character | The slot it stands at, from 0 |

- **Nothing is answered while it turns**, whatever is asked.
- A turn to the slot it stands at is answered at once.
- **A slot it does not have is ignored without a word**, so the driver refuses it before it is sent.
- Firmware before September 2014 knows the turns only. The driver cannot learn how many slots such a wheel has and does not connect to it.

### How many slots: what `MXP` answers

QHY's table calls the reply the highest slot, `4` for five of them and `F` for sixteen. Every driver that was tried on a wheel reads it as the **count**:
INDI, INDIGO, and AlpacaBridge, whose 7-slot wheel answers `7` and ignores a turn to `7`. TianWen does so since 12.0; before, it took the table's word and
showed one slot more than there is, and a turn to that one went nowhere. `F` is sixteen by both readings.

**If a wheel ever shows one slot too few, this is the place** (`QhyCfw3Connection.ReadSlotCountAsync`): its firmware then follows the table.

### Connect handshake

1. The port is opened at 9600 baud.
2. `VRS`, up to twelve times and 2 s each: 24 s, which is longer than the wheel takes to find its first slot. A date before 2014 is no date of a QHYCFW3's.
3. `MXP`. `0`, or no valid reply: the connect fails.

### Mapping to `IFilterWheelDriver`

| Member | On the wire | Connected, and no valid reply |
|---|---|---|
| `GetPositionAsync` | -1 while a turn is under way, and nothing is asked; else `NOW` | `IOException`, never -1, which would be a wheel that turns |
| `BeginMoveAsync` | one hexadecimal character, once the turn before has arrived | `IOException` where the port did not take it |
| `Filters` | as many as `MXP` said; names and focus offsets are the device URI's | |

Not connected, the position is -1 and a turn throws a `QHYDriverException`. A slot the wheel does not have is an `ArgumentOutOfRangeException`.

**The arrival is awaited beside the callers** (`QhyCfw3Connection.Turn`), at most 30 s and without the port's lock, so that nobody who asks for the position
waits for the wheel. An arrival that gets lost is no fault: the wheel is asked `NOW` next. A character of an earlier turn does not end this one.

### Discovery

`QhyCfw3SerialProbe` (9600 baud, shared pass, 500 ms, last in its group since it has no framing): `VRS`, then `MXP`. The device is
`FilterWheel://QHYDevice/QHYCFW3_<port>?port=serial:<port>` with the filters' slots seeded. **On Linux a scan cannot find it**, because opening the port
resets the wheel for 17 s; assigned by hand it connects.

### The fake

`FakeCfw3SerialDevice` (`TianWen.Lib.Tests`): a question is answered at once, and a turn when the test lets it arrive, or loses its arrival. It can still be
looking for its first slot, fall silent and take no writes.

### Not measured yet

The bench for both is #2909.

- The driver on a real wheel, above all the last slot of it (`MXP`), and a connect just after it was switched on.
- A wheel of ten slots or more: no source had one.

## A wheel on a camera's cable

`QHYCameraControlledFilterWheelDriver` asks the camera's SDK and shares the camera's handle, so its calls go through the camera SDK's gate (`EnterSdk`,
[`device-architecture.md`](device-architecture.md)). **-1 can mean two things there**: the wheel turns, or the SDK refused the question, which the
binding does not tell apart. A refusal therefore reads as a wheel that turns, until the wait for its slot runs out. It is left so on purpose: whether the
SDK also refuses while a wheel turns has not been measured, and a fault would make the retry reconnect a camera in mid-turn.
