using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using System;
using System.Data.Common;
using System.Diagnostics;
using System.Drawing; // Cần Add Reference: System.Drawing
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Xml.Linq;
// Alias để tránh xung đột
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace RealImageTrace
{
    public class ImageTraceCommands
    {
        // Đường dẫn đến file potrace.exe (Hãy sửa lại cho đúng đường dẫn máy bạn)
        // Hoặc copy potrace.exe vào C:\Windows\System32 để không cần đường dẫn
        private const string PotracePath = @"C:\AutoCAD_Tools\potrace.exe";

        [CommandMethod("REAL_TRACE")]
        public void RunRealTrace()
        {
            Document doc = AcadApp.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            // 1. Kiểm tra Potrace có tồn tại không
            if (!File.Exists(PotracePath))
            {
                ed.WriteMessage($"\n[Lỗi]: Không tìm thấy '{PotracePath}'. Vui lòng tải Potrace và cập nhật đường dẫn trong code.");
                return;
            }

            try
            {
                // 2. Chọn ảnh đầu vào
                PromptOpenFileOptions opts = new PromptOpenFileOptions("Chọn ảnh để Trace (JPG/PNG/BMP)");
                opts.Filter = "Image Files|*.jpg;*.jpeg;*.png;*.bmp";
                PromptFileNameResult result = ed.GetFileNameForOpen(opts);
                if (result.Status != PromptStatus.OK) return;

                string sourceImage = result.StringResult;

                ed.WriteMessage("\nĐang xử lý ảnh... (Bước 1/3: Chuẩn bị)");

                // 3. Chuẩn bị file trung gian
                // Potrace chỉ nhận file BMP thuần (bitmap), nên ta phải convert ảnh người dùng chọn sang BMP
                string tempBmp = Path.GetTempFileName().Replace(".tmp", ".bmp");
                string tempDxf = Path.GetTempFileName().Replace(".tmp", ".dxf");

                ConvertImageToBmp(sourceImage, tempBmp);

                ed.WriteMessage("\nĐang Vector hóa... (Bước 2/3: Chạy Potrace)");

                // 4. Gọi Potrace để convert BMP -> DXF
                // Tham số -b dxf: Xuất ra DXF
                // Tham số -u 10: Unit scale (để hình không bị quá bé)
                // Tham số --flat: Cố gắng làm phẳng các đường cong (tùy chọn)
                bool success = RunPotraceProcess(tempBmp, tempDxf);

                if (success && File.Exists(tempDxf))
                {
                    ed.WriteMessage("\nĐang nhập vào CAD... (Bước 3/3: Import DXF)");

                    // 5. Import file DXF kết quả vào bản vẽ hiện tại
                    ImportDxfToCurrentDrawing(doc, tempDxf);

                    ed.WriteMessage("\n--- Image Trace Hoàn Tất! ---");
                }
                else
                {
                    ed.WriteMessage("\n[Lỗi]: Potrace không tạo được file DXF.");
                }

                // 6. Dọn dẹp file rác
                TryDeleteFile(tempBmp);
                TryDeleteFile(tempDxf);
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\n[Lỗi hệ thống]: {ex.Message}");
            }
        }

        /// <summary>
        /// Chuyển đổi mọi định dạng ảnh sang BMP đen trắng (Format Potrace yêu cầu)
        /// </summary>
        private void ConvertImageToBmp(string inputPath, string outputPath)
        {
            using (Bitmap original = new Bitmap(inputPath))
            {
                // Convert sang format BMP đơn giản nhất để tránh lỗi header
                // Potrace xử lý tốt nhất với ảnh đen trắng, ta convert sang 1bpp hoặc giữ nguyên màu để potrace tự threshold
                using (Bitmap newBmp = new Bitmap(original))
                {
                    newBmp.Save(outputPath, ImageFormat.Bmp);
                }
            }
        }

        /// <summary>
        /// Chạy process potrace.exe ngầm
        /// </summary>
        private bool RunPotraceProcess(string inputBmp, string outputDxf)
        {
            try
            {
                ProcessStartInfo startInfo = new ProcessStartInfo();
                startInfo.FileName = PotracePath;
                // Cấu hình lệnh: Input -b dxf -o Output
                // -b dxf: Xuất định dạng DXF (AutoCAD đọc được ngay)
                // --opttolerance 0.2: Độ mịn đường cong (càng lớn càng đơn giản hóa)
                startInfo.Arguments = $"\"{inputBmp}\" -b dxf -o \"{outputDxf}\" --opttolerance 0.2";

                startInfo.WindowStyle = ProcessWindowStyle.Hidden; // Chạy ẩn
                startInfo.CreateNoWindow = true;
                startInfo.UseShellExecute = false;

                using (Process proc = Process.Start(startInfo))
                {
                    proc.WaitForExit();
                    return proc.ExitCode == 0;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Nhập nội dung file DXF vào ModelSpace hiện tại
        /// </summary>
        private void ImportDxfToCurrentDrawing(Document doc, string dxfPath)
        {
            Database destDb = doc.Database;

            // Tạo một database tạm để load file DXF
            using (Database tempDb = new Database(false, true))
            {
                // Đọc file DXF
                tempDb.DxfIn(dxfPath, null);

                // Copy các đối tượng từ tempDb sang database chính (destDb)
                using (Transaction sourceTr = tempDb.TransactionManager.StartTransaction())
                {
                    BlockTable tempBt = (BlockTable)sourceTr.GetObject(tempDb.BlockTableId, OpenMode.ForRead);
                    BlockTableRecord tempMs = (BlockTableRecord)sourceTr.GetObject(tempBt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                    // Lấy danh sách ID của tất cả đối tượng trong ModelSpace của file DXF
                    ObjectIdCollection idsToCopy = new ObjectIdCollection();
                    foreach (ObjectId id in tempMs)
                    {
                        idsToCopy.Add(id);
                    }

                    if (idsToCopy.Count > 0)
                    {
                        // Sử dụng IdMapping để copy giữa 2 database
                        IdMapping mapping = new IdMapping();
                        destDb.WblockCloneObjects(idsToCopy, destDb.CurrentSpaceId, mapping, DuplicateRecordCloning.Replace, false);
                    }

                    sourceTr.Commit();
                }
            }
        }

        private void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { /* Bỏ qua lỗi xóa file tạm */ }
        }
    }
}