#if NET11_0_OR_GREATER
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using PolymorphicOwned.EntityFrameworkCore.Metadata;

namespace PolymorphicOwned.EntityFrameworkCore.Interceptors;

/// <summary>
/// Fails queries and saves of a context that maps a union but lacks the interceptors. It listens to
/// EF Core's diagnostic events, because these are raised without <c>UsePolymorphicOwned()</c>.
/// </summary>
internal sealed class MissingInterceptorGuard :
    IObserver<DiagnosticListener>,
    IObserver<KeyValuePair<string, object?>>
{
    // Lazy, so a model built concurrently waits until the subscription is in place.
    private static readonly Lazy<IDisposable> Subscription =
        new(() => DiagnosticListener.AllListeners.Subscribe(new MissingInterceptorGuard()));

    public static void Enable() => _ = Subscription.Value;

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name == DbLoggerCategory.Name)
        {
            value.Subscribe(this, IsGuarded);
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        // DiagnosticListener ignores the filter above when another subscriber enabled the event.
        if (!IsGuarded(value.Key) || value.Value is not DbContextEventData { Context: { } context })
        {
            return;
        }

        var union = PolymorphicModelInfo.For(context.Model).FirstUnion;
        if (union is not null
            && context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors?
                .Contains(PolymorphicOwnedExtensions.SaveChangesInterceptor) != true)
        {
            throw new InvalidOperationException(
                $"Union property '{union.OwnerClrType.Name}.{union.NavigationName}' cannot be read or saved, because " +
                $"'{context.GetType().Name}' is missing the interceptors. Call UsePolymorphicOwned() on its options builder.");
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    private static bool IsGuarded(string eventName) =>
        eventName == CoreEventId.QueryCompilationStarting.Name || eventName == CoreEventId.SaveChangesStarting.Name;
}
#endif
