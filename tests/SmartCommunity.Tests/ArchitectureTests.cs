using System.Reflection;

namespace sql.Tests
{
    // 架構測試：用反射檢查專案之間的參照方向，守住模組化的邊界。
    // 規則（見 docs/PHASE3_MODULARIZATION_PLAN.md）：
    // - SharedKernel 不可以參照網站（sql）或任何模組。
    // 之後新增模組時，在這裡加上「模組只能參照 SharedKernel、不能互相參照」的檢查。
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
