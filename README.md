# AVOPSEMU_CSharp
Trình giả lập PlayStation 1 viết bằng C# (.NET 10), build qua CMake. Dự án đang ở giai đoạn sớm, **chưa chơi được game**.

## Trạng thái
| Module | Tình trạng |
|---|---|
| CPU R3000A + COP0 | chạy được; chưa có i-cache, write queue |
| GTE | đủ lệnh; mới test ít, chưa chạy test ROM |
| Ngắt, timers, DMA | rút gọn, thời gian xấp xỉ |
| GPU | phần mềm, vẽ theo đoạn ngang; có dither, texture window, lật sprite, kiểm tra mask. **Chưa build/đo tốc độ** |
| CD-ROM | lệnh cơ bản; đọc mọi FILE trong CUE; phát CD-DA và XA 4 bit; chưa gửi báo cáo vị trí khi Play |
| Giao diện WPF | chỉ Windows; đã chạy trên máy tác giả |
| SIO | tay cầm số ở cổng 1 (bàn phím, giao diện WPF); chưa có analog, cổng 2, thẻ nhớ |
| SPU | 24 voice ADPCM, ADSR, noise, reverb; CD-DA và XA. **Chưa build/chạy thử** |
| MDEC | 4/8/15/24 bit, DMA0/DMA1, hiển thị 24 bit. **Chưa build/chạy thử** |

## Yêu cầu
.NET 10 SDK, CMake 3.23+, và file BIOS 512 KB **do bạn tự dump từ máy của mình**. Repo không chứa BIOS hay game.

## Build và chạy
Windows: bấm đúp `CHAY.bat`, rồi chọn **Mở BIOS**.

Dòng lệnh (console, mọi hệ điều hành):

    cmake -S . -B build -DBIOS=/đường/dẫn/bios.bin
    cmake --build build
    ctest --test-dir build
    cmake --build build --target run

## Phím (giao diện WPF)
Mũi tên: D-pad. Z=✕, X=○, A=□, S=△. Q/W=L1/R1, 1/2=L2/R2. Enter=Start, Backspace=Select. Nên tắt bộ gõ tiếng Việt khi chơi.

## Đĩa thử
`python3 tools/make_test_disc.py test.bin`, mở file này: màn hình phải chuyển xanh lá.

## Tình trạng tương thích
- GTA1: hiện màn hình LOADING rồi dừng (ngoại lệ `break`). Đã sửa mục lục đĩa và trạng thái MDEC, **chưa thử lại với game**.
- Luôn mở file `.cue` (không mở riêng `.bin`) để game thấy đủ các track.
- Khi kẹt: bấm **Lưu log**; mục `LỖI ĐẦU TIÊN` và `TTY` ở cuối log cho biết chỗ dừng.

## Cấu trúc
`src/AVOPSEMU.Core` (phần cứng), `src/AVOPSEMU.App` (console), `src/AVOPSEMU.WPF` (giao diện), `tests/`, `docs/hardware-research/`.

## Nguồn và pháp lý
Tham khảo [PSX-SPX](https://psx-spx.consoledev.net/). Tài liệu này có phần lấy từ tài liệu của Sony, nên dự án **không tuyên bố clean-room**.
PlayStation là thương hiệu của Sony; dự án không liên kết với Sony.

## Đo hiệu năng (FPS, VBlank, âm thanh)
Giao diện WPF hiện thanh số đo (cập nhật mỗi ~1 giây thực); bản console in tổng kết khi xong. Cả hai ghi mục `Hiệu năng` vào `avopsemu.log`. Lớp đo: `src/AVOPSEMU.Core/PerfMeter.cs` (chỉ đọc bộ đếm, không đổi hành vi giả lập).

| Số đo | Ý nghĩa | Chuẩn |
|---|---|---|
| VBlank/s | VBlank ảo phát ra mỗi giây thực | ≈ 59,83 (NTSC, 263 dòng) khi chạy đủ tốc độ |
| Flip hiển thị/s | số lần game đổi vùng hiển thị (GP1 05h) ≈ FPS game; 0 nếu game không lật đệm | thường 20/30/60 |
| FPS giao diện | số khung WPF vẽ mỗi giây (bản console luôn 0) | ≤ ~60 (timer 16 ms) |
| Tốc độ % / MHz ảo | chu kỳ ảo mỗi giây thực so với 33,8688 MHz; chu kỳ là **xấp xỉ** (2 chu kỳ/lệnh) | 100% |
| SPU sinh/s | mẫu SPU sinh ra mỗi giây thực | 44100 khi chạy đủ tốc độ |
| Ra loa/s | mẫu thật đã đưa ra loa (chỉ WPF) | 44100 |
| Đệm (mẫu, ms) | dữ liệu chờ trong vòng đệm SPU | WPF giữ quanh 4096 mẫu ≈ 93 ms |
| Bỏ mẫu / underrun | vòng đệm đầy (mất mẫu) / loa cần mà đệm cạn (rè, vỡ tiếng) | 0 |
| Đỉnh / RMS (dBFS) | mức âm thanh đầu ra của SPU trước loa | -∞ khi im lặng |

Nguồn chuẩn: GPU NTSC 263 dòng x 3413 xung/dòng (mã DuckStation `gpu.h`; Mednafen `gpu.cpp` ghi ~16714,85 µs/khung); SPU 44100 Hz, 768 chu kỳ CPU/mẫu (PSX-SPX: SPU xử lý ở nhịp 44100 Hz, 300h chu kỳ); CPU 33,8688 MHz. Chưa hỗ trợ PAL (50 Hz).

## Hiển thị: ảnh chụp tại VBlank
BIOS vẽ thẳng vào buffer đang hiển thị (không lật đệm) và DMA đồ hoạ vẽ cả khung trong một lệnh `Step` (có thể vài ms thực), nên nếu giao diện đọc VRAM sống thì có lúc thấy ảnh vẽ dở (nhấp nháy). Vì vậy `Gpu.PublishFrame` chụp vùng hiển thị tại VBlank (luồng giả lập), `Gpu.AcquireFrame` cho giao diện lấy ảnh mới nhất qua bộ đệm ba không khoá; WPF chỉ vẽ ảnh đã chụp. Công cụ đo: `dotnet run -c Release --project tools/FlickerDiag -- <bios.bin> 440000000 live|snap 500` (live = đọc VRAM sống như bản cũ, snap = đọc ảnh chụp; in tỷ lệ lần đọc ra ảnh chưa từng tồn tại tại VBlank nào).

## Tối ưu âm thanh (16/12/2026)
Mục tiêu: bớt cấp phát bộ nhớ và phép tính thừa, **không đổi dữ liệu âm thanh đầu ra**.

- Reverb: hai mảng hệ số comb thành mảng tĩnh (trước đây cấp phát 2 mảng mỗi bước reverb, 22 050 bước/giây).
- Voice: bỏ nội suy Gauss khi ADSR = 0 hoặc voice đang phát noise (vẫn giải mã ADPCM, chạy IRQ, envelope, sweep như cũ).
- Đọc thanh ghi PMON/NON một lần mỗi mẫu thay vì mỗi voice.
- `Spu.Drain` chép theo khối; XA dùng lại bộ đệm; `AudioOut` đọc cờ waveOut mà không tạo bản sao struct.

**Mức kiểm chứng:** bản C# này **chưa build, chưa chạy** (máy sửa mã không có .NET SDK). **Chưa đo tốc độ** nên chưa biết nhanh hơn bao nhiêu. Chỉ có logic bỏ nội suy và `Drain` được chép sang C++ để so cũ/mới, gồm 5 đoạn (149 khối) trông giống ADPCM trong BIOS SCPH-101, tìm theo cấu trúc khối nên có thể không đúng hết là âm thanh, cùng thanh ghi ngẫu nhiên: 16 896 mẫu voice và 20 000 trường hợp `Drain` đều không sai lệch. Đây không phải là chạy BIOS.

Cách tự kiểm chứng: chạy `ctest`, rồi chạy bản console (`dotnet run -c Release --project src/AVOPSEMU.App -- <bios.bin> 440000000`) với cùng BIOS trước và sau khi sửa, so hai file `audio.wav` (`fc /b cu.wav moi.wav`); hai file phải giống hệt.

Chưa làm: PSX-SPX bản mới mô tả envelope bằng bộ đếm, mã hiện theo mô tả cũ (số chu kỳ chờ); reverb chưa lọc khi đổi tần số. Sửa hai mục này sẽ làm đổi âm thanh nên cần đối chiếu riêng.

## Log chẩn đoán
Bản console ghi `avopsemu.log` khi chạy xong; giao diện WPF có nút **Lưu log**. BIOS đã vào được menu chính (thử bằng bản console).

## Tối ưu CPU và giao diện (16/12/2026)
- CPU/bus: nạp lệnh RAM/BIOS đi đường nhanh; đọc ghi 2/4 byte một lần; `Io.Tick` chỉ inline phần kiểm tra; đếm I/O bằng mảng. Timing không đổi.
- JIT: `TieredCompilation=false` cho App và WPF.
- Giao diện: vẽ theo `CompositionTarget.Rendering`, chữ cập nhật 4 lần/giây, đổi ảnh bằng `DisplayFrame.Blit`.

**Kiểm chứng** (Linux x64, 1 nhân, .NET 10, BIOS SCPH-101, không đĩa): test đều OK; `audio.wav`, `frame.ppm`, log (trừ số đo) giống bản trước sau 440 triệu lệnh. 7 vòng x 300 triệu lệnh: trung vị 20,0 → 28,7 MIPS (dao động giữa các lần lớn). Chỉ tắt phân tầng, không sửa mã: 21,6 MIPS.
**Chưa kiểm chứng:** WPF chưa build/chạy thật (chỉ kiểm cú pháp, kiểu bằng lớp giả), chưa đo FPS giao diện, chưa đo trên Windows nhiều nhân, chưa thử game.
So JIT cũ/mới trên máy bạn: `set DOTNET_TieredCompilation=1` (hoặc `0`) trước khi chạy.

## FPS giao diện (16/12/2026, lần 2)
- `FramePacer`: luồng giả lập giữ nhịp theo đồng hồ từng VBlank (trước đây chờ theo vòng đệm âm thanh), chỉnh ±1% theo mức đệm; không có loa thì vẫn chạy đúng 59,8 khung/giây.
- GPU: đường tắt cho tam giác không texture, không trộn; inline `Shade`/`Texel`.
- Kiểm chứng (Linux 1 nhân): VRAM giống bản trước sau 60.000 đa giác ngẫu nhiên; menu BIOS cho trạng thái giống hệt, nhanh hơn 14–21% (4 cặp).
- `tools/PacingDiag` mô phỏng loa + giao diện 60 Hz: bản cũ 48–54 FPS, bản mới 53–54. Hai lượt chạy không đủ để khẳng định cải thiện. WPF chưa build/chạy thật.
