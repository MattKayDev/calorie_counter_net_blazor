namespace CalorieTracker.Services;

public interface IPwaInstallService
{
    Task<bool> ShouldShowIosInstallBannerAsync();
    Task DismissIosInstallBannerAsync();
}

public sealed class NoOpPwaInstallService : IPwaInstallService
{
    public Task<bool> ShouldShowIosInstallBannerAsync() => Task.FromResult(false);
    public Task DismissIosInstallBannerAsync() => Task.CompletedTask;
}
