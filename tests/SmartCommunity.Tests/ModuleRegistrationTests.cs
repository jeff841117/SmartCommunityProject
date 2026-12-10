using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace SmartCommunity.Tests
{
    // 模組註冊測試：Program.cs 改成呼叫 AddSharedKernel / AddReservationsModule / AddIdentityModule 之後，
    // 啟動真正的網站主機，確認每個模組的服務都取得到、生命週期和以前一樣，背景服務也都有註冊。
    // 之後新增模組或在模組裡新增服務時，把型別加進下面的清單。
    [Collection("Database")]
    public class ModuleRegistrationTests : IClassFixture<AuthenticationTests.SiteFactory>
    {
        private readonly AuthenticationTests.SiteFactory _factory;

        public ModuleRegistrationTests(AuthenticationTests.SiteFactory factory)
        {
            _factory = factory;
        }

        public static TheoryData<Type> ScopedServices => new()
        {
            // SharedKernel
            typeof(DBmanager), typeof(AdminActionLogRepository), typeof(AdminActionLogService),
            // Reservations
            typeof(EquipmentRepository), typeof(ReservationRepository), typeof(QueueRepository),
            typeof(EquipmentStateNotifier), typeof(QueueProcessingCoordinator),
            typeof(EquipmentService), typeof(ReservationService), typeof(QueueService), typeof(FutureReservationPlanningService),
            // Announcements
            typeof(AnnouncementRepository), typeof(AnnouncementService),
            // Billing
            typeof(BillRepository), typeof(BillService),
            // Parcels
            typeof(ParcelRepository), typeof(ParcelService),
            // Identity
            typeof(AccountRepository), typeof(PasswordResetEmailBridge), typeof(AccountService),
            typeof(HouseholdRepository), typeof(HouseholdService), typeof(IHouseholdDirectory),
            // Web
            typeof(SmartCommunity.Web.Services.CurrentUserService)
        };

        [Theory]
        [MemberData(nameof(ScopedServices))]
        public void 每個請求一份的服務_同一個請求內相同_不同請求不同(Type serviceType)
        {
            using var first = _factory.Services.CreateScope();
            using var second = _factory.Services.CreateScope();

            var a = first.ServiceProvider.GetRequiredService(serviceType);
            Assert.Same(a, first.ServiceProvider.GetRequiredService(serviceType));
            Assert.NotSame(a, second.ServiceProvider.GetRequiredService(serviceType));
        }

        [Fact]
        public void 戶別查詢介面和HouseholdService是同一個物件()
        {
            // 其他模組透過 IHouseholdDirectory 查戶別；同一個請求內要拿到同一份 HouseholdService，不會各自建立一份。
            using var scope = _factory.Services.CreateScope();
            Assert.Same(scope.ServiceProvider.GetRequiredService<HouseholdService>(), scope.ServiceProvider.GetRequiredService<IHouseholdDirectory>());
        }

        [Fact]
        public void 全站共用的服務是單例()
        {
            using var first = _factory.Services.CreateScope();
            using var second = _factory.Services.CreateScope();

            foreach (var type in new[] { typeof(TaiwanClock), typeof(TimeProvider), typeof(PasswordResetEmailQueue) })
            {
                Assert.Same(first.ServiceProvider.GetRequiredService(type), second.ServiceProvider.GetRequiredService(type));
            }

            // 寄信設定有綁定到 appsettings 的 PasswordResetEmail 區段（測試把 Python 寄信關掉）。
            var options = _factory.Services.GetRequiredService<IOptions<PasswordResetEmailOptions>>().Value;
            Assert.False(options.EnablePythonBridge);
        }

        [Fact]
        public void 本機機密設定檔排在appsettings之後_環境變數之前()
        {
            // 機密檔若排在最後，會蓋掉環境變數與測試設定（例如關不掉寄信）。Program.cs 把它插在 appsettings*.json 之後。
            var providers = ((IConfigurationRoot)_factory.Services.GetRequiredService<IConfiguration>()).Providers.ToList();
            int IndexOf(Func<IConfigurationProvider, bool> match) => providers.FindIndex(p => match(p));
            static string? JsonPath(IConfigurationProvider p) => (p as JsonConfigurationProvider)?.Source.Path;

            var secretsIndex = IndexOf(p => JsonPath(p) == "appsettings.LocalSecrets.json");
            var lastAppSettingsIndex = providers.FindLastIndex(p =>
                JsonPath(p) is { } path && path.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) && path != "appsettings.LocalSecrets.json");
            var lastEnvironmentIndex = providers.FindLastIndex(p => p is EnvironmentVariablesConfigurationProvider);

            Assert.True(secretsIndex >= 0, "沒有載入 appsettings.LocalSecrets.json");
            Assert.True(lastAppSettingsIndex < secretsIndex, "LocalSecrets 必須排在 appsettings*.json 之後（才能覆蓋一般設定）");
            Assert.True(secretsIndex < lastEnvironmentIndex, "LocalSecrets 必須排在環境變數之前（環境變數才能覆蓋它）");
        }

        [Fact]
        public void 兩個背景服務都有註冊_順序和以前一樣()
        {
            // 背景服務的啟動順序來自 Program.cs 呼叫模組註冊的先後（先 AddReservationsModule 再 AddIdentityModule）。
            // 若調整那幾行的順序導致這個測試失敗，請確認新的啟動順序是刻意的，再更新這裡的期望值。
            var hostedTypes = _factory.Services.GetServices<IHostedService>()
                .Select(s => s.GetType())
                .Where(t => t == typeof(ExpiredReservationCheckerService) || t == typeof(PasswordResetEmailWorker))
                .ToList();

            Assert.Equal(new[] { typeof(ExpiredReservationCheckerService), typeof(PasswordResetEmailWorker) }, hostedTypes);
        }
    }
}
