# NEXUS-3D

**NEXUS-3D** là ứng dụng Windows để xem, chỉnh sửa và chuyển đổi công trình Minecraft, mô hình Bedrock và Voxel JSON. Bạn có thể mở một công trình để xem từng block, chỉnh tư thế mô hình theo khớp rồi xuất sang schematic, hoặc dùng dòng lệnh để chuyển đổi cả thư mục.

**Phiên bản 1.4.1** · Windows x64 · .NET 10 · [Giấy phép MIT](LICENSE)

[Tải bản phát hành](https://github.com/ManhCuong-Code/NEXUS-3D/releases) · [Thay đổi theo phiên bản](RELEASE_NOTES.md) · [Tệp mẫu](tests/Fixtures) · [Tài liệu kỹ thuật](documentation)

## Bắt đầu trên Windows

Chọn gói phù hợp trong trang phát hành. Các gói Windows x64 đã kèm .NET runtime.

| Gói | Cách dùng |
| --- | --- |
| Bộ cài `.exe` | Chạy bộ cài, chọn thành phần cần dùng rồi mở **NEXUS-3D** từ Start Menu. |
| `NEXUS-3D-Portable-*.zip` | Giải nén toàn bộ gói vào một thư mục rồi chạy `NEXUS3D.App.exe`. |
| `nexus3d-cli-*.zip` | Giải nén, mở PowerShell trong thư mục đó và chạy `.\nexus3d.exe --help`. |

### Thử với một công trình mẫu

1. Mở **3D Editor**, chọn **+ Open Model** hoặc nhấn `Ctrl+O`. Nếu đã tải mã nguồn, dùng [ngôi nhà Sponge v2](tests/Fixtures/SpongeV2/small_house_v2.schem).
2. Nhấn `Home` để đưa toàn bộ công trình vào khung nhìn. Chọn một block để xem tọa độ, mã định danh và trạng thái trong bảng bên trái.
3. Chọn **Chọn resource pack…** để nạp thư mục tài nguyên, hoặc **Mở ZIP, JAR, MCPACK…** để nạp trực tiếp tệp nén.
4. Chọn **Convert This Model…**, chọn định dạng đích và đường dẫn đầu ra, xem cảnh báo rồi nhấn **Convert Now**. Khi xuất sang Bedrock, giữ `.geo.json` và ảnh `.png` đi kèm trong cùng thư mục.

## Định dạng và dữ liệu được giữ lại

| Định dạng | Tệp | Dữ liệu chính |
| --- | --- | --- |
| [Sponge v2](documentation/formats/sponge-v2.md) và [Sponge v3](documentation/formats/sponge-v3.md) | `.schem` | Kích thước, độ lệch vị trí, bảng block, trạng thái và dữ liệu block entity. |
| [Legacy MCEdit](documentation/formats/legacy-schematic.md) | `.schematic` | ID số, metadata và `AddBlocks`. Một số block hiện đại thiếu ID tương ứng trong bản cũ. |
| [Bedrock Geometry](documentation/formats/bedrock-geometry-specification.md) | `.geo.json` | Phân cấp xương, khối hộp, điểm xoay, góc xoay và tọa độ UV. Ảnh skin được nạp riêng. |
| [Voxel JSON](documentation/formats/voxel-json-specification.md) | `.voxel.json`, `.json` | Lưới voxel NEXUS, danh sách voxel thưa và mô hình khối hộp Minecraft dùng `elements`. |

Với tệp `.json` thông thường, ứng dụng đọc nội dung để phân biệt Bedrock và Voxel JSON. Khi đặt tên tệp đầu ra, dùng `.geo.json` cho Bedrock và `.voxel.json` cho voxel để thể hiện rõ định dạng.

- **Bedrock → schematic** tạo công trình tĩnh từ tư thế đang chọn. Các khớp và UV được dùng để xác định hình dạng, màu block. Hãy giữ bản `.geo.json` và skin để chỉnh khớp về sau.
- **Schematic → Bedrock** tạo hình học và một ảnh PNG chứa bảng màu block. Chi tiết bề mặt trong resource pack dùng để xem trước có thể khác ảnh màu xuất ra.
- **Voxel JSON** giữ riêng các khối `elements` có cùng điểm `from`. Với danh sách `voxels`, mặc định phần tử cuối được giữ khi nhiều voxel trùng tọa độ trên cùng lớp. Ứng dụng cảnh báo khi số phần tử nạp được thấp hơn số khai báo.

Bản 1.4.1 chưa hỗ trợ mở trực tiếp `.litematic`, dự án `.bbmodel` hoặc Wavefront OBJ/MTL. Hãy xuất công trình Litematica thành `.schem` và xuất mô hình Bedrock từ Blockbench thành `.geo.json` kèm skin PNG.

## Xem và chỉnh sửa mô hình

### Skin Bedrock và tư thế khớp

Với mô hình `ThangMay.geo.json`, đặt `ThangMay.png` cạnh tệp JSON. Nếu skin nằm ở nơi khác, mở **Geometry Diagnostics → Chọn ảnh skin PNG…**. Dùng ảnh gốc theo đúng bố cục UV của mô hình. Một skin 256×256 có thể chứa nhiều vùng ảnh cho các mặt khác nhau.

Chọn khớp trong cây xương, chỉnh góc **X**, **Y**, **Z** và dùng **Đặt lại khớp** để khôi phục góc ban đầu. Chọn **Xuất tư thế hiện tại → .schem** để chuyển tư thế đang hiển thị thành công trình. Khi đích là Bedrock, hộp thoại chuyển đổi cũng cho phép đóng gói **Bedrock Resource Pack (.mcpack)**.

### Hình dạng và texture của từng block

Tệp schematic lưu block và trạng thái của chúng. Để hiển thị các chi tiết như bậc thang, nửa khối và texture từng mặt, chọn resource pack phù hợp với phiên bản công trình.

- Với gói Java, chọn thư mục chứa `assets/`. Bộ dựng hình đọc `blockstates`, `models` và `textures` theo namespace. Ví dụ, một nửa khối cao 8 đơn vị trên lưới 16 đơn vị sẽ chiếm nửa chiều cao block.
- Với gói texture kiểu cũ, ứng dụng cũng nhận thư mục `textures/blocks/`. Mức độ chi tiết phụ thuộc vào mô hình và ảnh có trong gói.
- Để mở mô hình nằm trong `.mcpack`, giải nén gói rồi mở tệp `.geo.json` trong `models/entity/`. Nút **Mở ZIP, JAR, MCPACK…** trong bảng schematic dùng để nạp tài nguyên hiển thị.

### Kích thước và màu khi xuất schematic

Trong **Schematic longest edge (blocks)**, đặt `0` để dùng kích thước mặc định hoặc chọn `1–512` để ấn định số block trên cạnh dài nhất. Hai cạnh còn lại được điều chỉnh theo tỷ lệ. Khi thu nhỏ, các chi tiết mỏng có thể cùng rơi vào một ô.

Khi chuyển Bedrock hoặc Voxel JSON sang `.schem`, tùy chọn **Minecraft Java (.jar)…** dùng texture của phiên bản Java để chọn block gần màu và lấy `DataVersion` từ trường `world_version` trong `version.json`. Để trống đường dẫn nếu muốn dùng bảng màu mặc định.

### Điều khiển khung nhìn 3D

| Thao tác | Chuột hoặc phím |
| --- | --- |
| Dịch khung nhìn lên, xuống, trái, phải | Giữ chuột phải và kéo |
| Xoay góc nhìn | Giữ chuột giữa và kéo, hoặc `Alt` + kéo chuột trái |
| Phóng to, thu nhỏ | Lăn bánh xe chuột |
| Đưa toàn cảnh hoặc phần đang chọn vào khung | `Home` hoặc `F` |
| Đặt lại camera | `0` |
| Nhìn từ trước, bên phải, phía trên | `1`, `3`, `7` |
| Chuyển giữa phối cảnh và trực giao | `5` |
| Chọn, di chuyển, xoay, đổi tỷ lệ, chỉnh tâm xoay | `Q`, `W`, `E`, `R`, `T` |
| Hoàn tác, làm lại, bỏ chọn | `Ctrl+Z`, `Ctrl+Y`, `Esc` |

## Dòng lệnh

Giao diện Windows xử lý từng mô hình. Dùng lệnh `batch` khi cần chuyển đổi cả thư mục. Các ví dụ PowerShell dưới đây chạy từ thư mục gốc của mã nguồn sau khi build bản Release. Nếu dùng gói CLI đã giải nén, đặt `$cli` thành đường dẫn đến `nexus3d.exe` và thay đường dẫn tệp mẫu bằng tệp của bạn.

```powershell
$cli = '.\src\Nexus3D.CLI\bin\Release\net10.0\nexus3d.exe'
& $cli --version
& $cli formats list
& $cli --help
```

### Chuyển một tệp

```powershell
# Tạo house.geo.json và house.png
& $cli convert -i .\tests\Fixtures\SpongeV2\small_house_v2.schem -o .\exports\house.geo.json

# Chuyển lại thành schematic có cạnh dài nhất 32 block
& $cli convert -i .\exports\house.geo.json -o .\exports\house-32.schem --schem-size 32
```

Lệnh `convert` suy ra định dạng đích từ tên tệp sau `-o`. Thêm `--minecraft-jar "C:\Minecraft\versions\1.21.1\1.21.1.jar"` nếu muốn dùng bảng màu của một phiên bản Java có trên máy. Chỉ thêm `--overwrite` khi muốn thay thế tệp đích đã tồn tại. Nếu ảnh PNG cùng tên có nội dung khác, chọn tên đầu ra mới để giữ ảnh cũ.

### Chuyển nhiều tệp

```powershell
& $cli batch -i .\tests\Fixtures\SpongeV3 -o .\exports\batch -f geo.json -e .schem --parallel 2 --json-report .\exports\batch.json
& $cli jobs list --limit 10
```

Bộ xử lý quét cả thư mục con và ghi kết quả vào một thư mục đích. Dùng `-f schem`, `-f geo.json` hoặc `-f voxel.json` để đặt đuôi tệp. Chọn thư mục đầu ra nằm ngoài thư mục nguồn và kiểm tra các tệp trùng tên trước khi chạy. Thêm `--stop-on-error` nếu muốn dừng ngay khi một tệp lỗi.

Trong PowerShell, kiểm tra `$LASTEXITCODE` ngay sau lệnh. Mã `0` nghĩa là thành công, `2` là sai tham số, `3` là đầu vào không hợp lệ, `4` là lỗi chuyển đổi, `5` là một phần tác vụ hàng loạt thất bại, `6` là đã hủy và `1` là lỗi khác.

## Xử lý sự cố

| Triệu chứng | Cách kiểm tra |
| --- | --- |
| Mô hình Bedrock màu xám | Đối chiếu **Total Cubes**, **Cubes With UV** và **Textures Found**. Nếu đã đủ khối nhưng thiếu ảnh, chọn lại skin PNG. |
| Công trình chỉ có màu đơn hoặc thiếu chi tiết | Xem danh sách block thiếu tài nguyên, kiểm tra thư mục gốc của pack và phiên bản block. |
| Hiện cảnh báo nạp được `2/3` phần tử | Di chuột lên cảnh báo để xem chi tiết. Ví dụ, `$.elements[2].to` chỉ tọa độ kết thúc của phần tử thứ ba. Sửa tệp nguồn rồi mở lại. |
| Camera quá gần hoặc mô hình nằm ngoài màn hình | Nhấn `Home` để lấy toàn cảnh, sau đó chọn đối tượng và nhấn `F`. |
| Cần tra cứu lỗi hoặc cấu hình | Mở `%LOCALAPPDATA%\NEXUS3D\` để xem `Logs\`, `nexus3d.settings.json` và cơ sở dữ liệu `nexus3d.sqlite`. |

## Phát triển từ mã nguồn

Dùng **Windows x64**, **.NET 10 SDK** và PowerShell. Chạy từ thư mục chứa [NEXUS-3D.sln](NEXUS-3D.sln).

```powershell
dotnet restore NEXUS-3D.sln
dotnet build NEXUS-3D.sln -c Release --no-restore
dotnet run --project .\src\NEXUS3D.App\NEXUS3D.App.csproj -c Release --no-build
```

Để cài bản build cho tài khoản Windows hiện tại, chạy `.\scripts\install.ps1`. [Script cài đặt](scripts/install.ps1) mặc định dùng `%LOCALAPPDATA%\Programs\NEXUS-3D\`, tạo lối tắt Desktop và Start Menu, rồi thêm thư mục CLI vào `PATH` của người dùng. Mở cửa sổ PowerShell mới để gọi `nexus3d` trực tiếp.

### Kiến trúc

Các bộ đọc chuyển tệp nguồn thành [Universal Scene Model (USM)](documentation/USM_SPECIFICATION.md). Cùng một cảnh `Scene3D` có thể được đưa vào khung nhìn để chỉnh sửa hoặc chuyển qua bộ xuất. Nhờ đó, khi gặp lỗi thiếu chi tiết, có thể đối chiếu dữ liệu ở ba thời điểm — sau khi đọc, khi dựng hình và sau khi mở lại tệp xuất.

| Khu vực trong kho mã | Trách nhiệm |
| --- | --- |
| [NEXUS3D.App](src/NEXUS3D.App) và [Nexus3D.CLI](src/Nexus3D.CLI) | Giao diện WPF theo MVVM và các lệnh tự động hóa. |
| [Application](src/NEXUS3D.Application), [Domain](src/NEXUS3D.Domain), [Shared](src/NEXUS3D.Shared) | Điều phối mở tệp, quản lý phiên làm việc, cấu trúc cảnh, toán học và kiểu kết quả. |
| [Formats.Abstractions](src/NEXUS3D.Formats.Abstractions), [Schematic](src/NEXUS3D.Formats.Schematic), [VoxelJson](src/NEXUS3D.Formats.VoxelJson), [BedrockGeometry](src/NEXUS3D.Formats.BedrockGeometry) | Nhận diện định dạng, đọc, kiểm tra, ánh xạ sang USM và ghi tệp. |
| [Conversion.Engine](src/NEXUS3D.Conversion.Engine), [Voxelization.Engine](src/NEXUS3D.Voxelization.Engine), [Conversion.Batch](src/NEXUS3D.Conversion.Batch) | Lập kế hoạch chuyển đổi, lấy mẫu màu, tạo voxel, đổi kích thước và chạy hàng loạt. |
| [Rendering](src/NEXUS3D.Rendering) và [Editor.Engine](src/NEXUS3D.Editor.Engine) | Dựng hình, camera, chọn đối tượng, biến đổi và hoàn tác. |
| [Infrastructure](src/NEXUS3D.Infrastructure) | Lưu cấu hình, nhật ký, lịch sử SQLite và đăng ký định dạng. |
| [Plugin.SDK](src/NEXUS3D.Plugin.SDK) và [PluginSystem](src/NEXUS3D.PluginSystem) | Hợp đồng mở rộng, nạp và quản lý vòng đời plugin. |

### Kiểm thử

```powershell
# Kiểm thử phần đọc, ghi JSON và khung nhìn
dotnet test .\tests\NEXUS3D.VoxelJson.Tests -c Release
dotnet test .\tests\NEXUS3D.Rendering.Integration.Tests -c Release

# Toàn bộ solution theo cấu hình của quy trình phát hành
dotnet test NEXUS-3D.sln -c Release -m:1 --blame-hang-timeout 3m -- xUnit.ParallelizeTestCollections=false
```

Thư mục [tests/Fixtures](tests/Fixtures) có mẫu Sponge v2/v3, MCEdit, Bedrock, Voxel JSON và dữ liệu cố ý làm hỏng để kiểm tra lỗi. Khi sửa bộ đọc hoặc ghi, hãy đối chiếu số phần tử, vị trí, kích thước và thuộc tính sau một vòng mở → xuất → mở lại.

### Plugin và đóng gói

Tham khảo [plugin RawVox mẫu](plugins/NEXUS3D.Sample.Plugin), [manifest](plugins/NEXUS3D.Sample.Plugin/manifest.json) và [tài liệu Plugin SDK](documentation/formats/plugin-sdk-architecture.md). Dùng `nexus3d plugins list` để xem plugin đã cài. Trình quản lý plugin dùng `%APPDATA%\NEXUS-3D\plugins\` và `%APPDATA%\NEXUS-3D\PluginData\`.

**Trước khi đóng gói**, chuyển các bản phát hành cần giữ ra khỏi `dist/`. [Script đóng gói](scripts/package-release.ps1) xóa và tạo lại thư mục này.

```powershell
.\scripts\package-release.ps1 -Configuration Release -Runtime win-x64 -Version 1.4.1
```

Kết quả gồm ZIP portable, ZIP CLI, gói SDK NuGet, plugin mẫu và `SHA256SUMS.txt`. Nếu máy có Inno Setup, script tạo thêm bộ cài từ [nexus3d_setup.iss](installer/nexus3d_setup.iss). [GitHub Actions](.github/workflows/release.yml) chạy kiểm thử, đóng gói và phát hành khi đẩy thẻ `v*` hoặc khi chạy thủ công với một thẻ có sẵn.

## Tài liệu tham khảo

- [Kiến trúc dự án](documentation/ARCHITECTURE.md) · [Quy trình chuyển đổi](documentation/formats/conversion-engine-architecture.md)
- [Cấu trúc NBT](documentation/formats/nbt-format.md) · [Giải mã palette](documentation/algorithms/palette-decoding.md) · [Ánh xạ block state](documentation/algorithms/blockstate-mapping.md)
- [Dựng hình](documentation/formats/rendering-engine-architecture.md) · [Trình chỉnh sửa 3D](documentation/formats/interactive-3d-editor-architecture.md) · [Xử lý hàng loạt](documentation/formats/batch-processing-cli-architecture.md)

## Giấy phép

NEXUS-3D được phân phối theo [giấy phép MIT](LICENSE). Bản quyền © 2026 ManhCuong-Code và các cộng tác viên NEXUS 3D.
