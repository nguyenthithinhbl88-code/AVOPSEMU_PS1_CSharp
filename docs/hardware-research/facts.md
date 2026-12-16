# Sổ sự kiện (ID theo báo cáo vòng 1; nguồn https://psx-spx.consoledev.net/)
| ID | Áp dụng trong mã | Trạng thái |
|---|---|---|
| CPU-01/02 | load/branch delay | có test |
| CPU-03..05 | thời gian MULT/DIV | cài đặt, chưa test |
| CPU-06..08 | vector, PRID, RFE | cài đặt |
| MEM-01/02/05 | bản đồ bộ nhớ | một phần |
| (ngoài báo cáo) | TTY hook A(3Ch)/B(3Dh); DEV0 đọc FFh | CẦN XÁC MINH |

Chưa làm: i-cache, write queue, waitstate, SPU, MDEC, SIO, WPF, CI.
CMake C#: DOTNET_SDK chỉ dành cho Visual Studio generator, nên dự án gọi dotnet CLI.
| CD-01..05 | CdRom.cs (rút gọn, độ trễ xấp xỉ) | có test đọc sector |
| GTE-01..05 | Gte.cs | test RTPS/NCLIP |
| (ngoài báo cáo) | SIO giả: JOY_STAT TX sẵn sàng, JOY_DATA FFh | CẦN XÁC MINH |
