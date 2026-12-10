using System.Reflection;
using System.Xml.Linq;

namespace SmartCommunity.Tests
{
    // 架構測試：用反射檢查專案之間的參照方向，守住模組化的邊界。
    // 規則（見 docs/PHASE3_MODULARIZATION_PLAN.md）：
    // - SharedKernel 不可以參照網站（sql）或任何模組。
    // - 每個模組（src/Modules/*）只能參照 SharedKernel，不能參照網站或其他模組。
    // 檢查兩層：組件實際用到的參照（反射），以及 csproj 宣告的專案參照（就算程式還沒用到也擋）。
    // 新增模組時：在 ModuleAssemblies 加上代表型別即可；csproj 檢查會自動掃到 src/Modules 底下的新專案。
    public class ArchitectureTests
    {
        private const string SharedKernelAssembly = "SmartCommunity.SharedKernel";
        private const string WebAssembly = "sql";

        [Fact]
        public void SharedKernel不參照網站或任何模組()
        {
            var referenced = typeof(TaiwanClock).Assembly
                .GetReferencedAssemblies()
                .Select(a => a.Name)
                .ToList();

            Assert.Equal(SharedKernelAssembly, typeof(TaiwanClock).Assembly.GetName().Name);
            Assert.DoesNotContain(WebAssembly, referenced);
            Assert.DoesNotContain(referenced, name => name != null && name.StartsWith("SmartCommunity.", StringComparison.Ordinal));
        }

        // 每個模組挑一個代表型別，用來取得它的組件。
        public static TheoryData<string, Type> ModuleAssemblies => new()
        {
            { "SmartCommunity.Announcements", typeof(AnnouncementService) },
            { "SmartCommunity.Billing", typeof(BillService) },
            { "SmartCommunity.Identity", typeof(AccountService) },
            { "SmartCommunity.Parcels", typeof(ParcelService) },
            { "SmartCommunity.Reservations", typeof(ReservationService) }
        };

        [Theory]
        [MemberData(nameof(ModuleAssemblies))]
        public void 模組只參照SharedKernel(string moduleName, Type representative)
        {
            var assembly = representative.Assembly;
            Assert.Equal(moduleName, assembly.GetName().Name);

            var referenced = assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
            Assert.DoesNotContain(WebAssembly, referenced);
            Assert.All(
                referenced.Where(name => name != null && name.StartsWith("SmartCommunity.", StringComparison.Ordinal)),
                name => Assert.Equal(SharedKernelAssembly, name));
        }

        [Fact]
        public void csproj宣告的專案參照方向正確()
        {
            var srcDirectory = Path.Combine(FindRepositoryRoot(), "src");

            // SharedKernel 不可以有任何專案參照。
            var sharedKernelProject = Path.Combine(srcDirectory, SharedKernelAssembly, SharedKernelAssembly + ".csproj");
            Assert.Empty(ProjectReferences(sharedKernelProject));

            // 每個模組只能參照 SharedKernel。
            var moduleProjects = Directory.GetFiles(Path.Combine(srcDirectory, "Modules"), "*.csproj", SearchOption.AllDirectories);
            Assert.NotEmpty(moduleProjects);
            foreach (var project in moduleProjects)
            {
                Assert.All(ProjectReferences(project), reference =>
                    Assert.True(reference == SharedKernelAssembly, $"{Path.GetFileName(project)} 不可以參照 {reference}"));
            }
        }

        // 列出 csproj 裡 ProjectReference 指向的專案名稱（不含副檔名）。
        private static List<string> ProjectReferences(string projectPath)
        {
            return XDocument.Load(projectPath)
                .Descendants("ProjectReference")
                .Select(e => Path.GetFileNameWithoutExtension(((string?)e.Attribute("Include") ?? string.Empty).Replace('\\', '/')))
                .ToList();
        }

        // 從測試執行目錄往上找到放 SmartCommunity.sln 的 repo 根目錄。
        private static string FindRepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "SmartCommunity.sln")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName ?? throw new InvalidOperationException("找不到 SmartCommunity.sln，無法定位 repo 根目錄。");
        }

        [Fact]
        public void 共用元件都放在SharedKernel組件()
        {
            // 這些型別搬到 SharedKernel 後，網站與測試都透過專案參照使用同一份。
            var sharedTypes = new[]
            {
                typeof(TaiwanClock), typeof(DBmanager), typeof(ApiOperationResponse), typeof(ApiResponseFactory),
                typeof(BusinessRuleException), typeof(ApiExceptionTranslator), typeof(AdminActionLogService),
                typeof(AdminActionLogRepository), typeof(CurrentUser), typeof(UserRoles)
            };

            Assert.All(sharedTypes, type => Assert.Equal(SharedKernelAssembly, type.Assembly.GetName().Name));
        }
    }
}
