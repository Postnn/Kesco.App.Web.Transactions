using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.Inventory;
using Microsoft.AspNetCore.Components.Authorization;

namespace Kesco.App.Web.Transactions.Services;

/// <summary>Хранит текущего сотрудника в пределах одного Blazor circuit.</summary>
public sealed class TransactionUserContext
{
    private readonly DbManager _users;

    /// <summary>Создаёт контекст на штатном подключении Инвентаризации.</summary>
    public TransactionUserContext([Microsoft.Extensions.DependencyInjection.FromKeyedServices("DS_user")] DbManager users)
        => _users = users;

    /// <summary>Текущий сотрудник после первой интерактивной загрузки.</summary>
    public Employee? CurrentUser { get; private set; }

    /// <summary>Определяет сотрудника один раз по доверенной Windows-идентичности.</summary>
    public async Task<Employee> RequireAsync(AuthenticationStateProvider authentication, CancellationToken cancellationToken = default)
    {
        if (CurrentUser is not null)
            return CurrentUser;
        var state = await authentication.GetAuthenticationStateAsync();
        var employee = await Employee.GetCurrentWithRolesAsync(_users, state.User.Identity?.Name, cancellationToken);
        CurrentUser = employee is { Id: > 0 }
            ? employee
            : throw new UnauthorizedAccessException("Не удалось определить сотрудника.");
        return CurrentUser;
    }
}
