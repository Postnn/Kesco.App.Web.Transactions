using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Components.Presence;

namespace Kesco.App.Web.Transactions.Components.Pages;

public partial class FinOp
{
    private ClayPresenceTarget? _presenceTarget;
    private int _presenceEmployeeId;

    private ClayPresenceTarget? GetPresenceTarget()
    {
        if (_done || !_loaded || _access?.CanBrowse != true || _original is not { Id: > 0 } row ||
            _model?.Id != row.Id || Session.CurrentUser is not { Id: > 0 } employee)
        {
            _presenceTarget = null;
            return null;
        }
        var employeeId = employee.Id;
        var key = ClayPresenceKey.Create("DS_doc", "vwТранзакции", row.Id);
        if (_presenceEmployeeId == employeeId && _presenceTarget?.Key == key) return _presenceTarget;
        _presenceEmployeeId = employeeId;
        ClayPresenceTarget? target = null;
        bool Current() => ReferenceEquals(_presenceTarget, target) && !_done && _original?.Id == row.Id &&
            _model?.Id == row.Id && Session.CurrentUser?.Id == employeeId;
        target = new(key, async (principal, token) =>
        {
            if (!Current() || principal.Identity is not { IsAuthenticated: true, Name: { Length: > 0 } login })
                return null;
            try
            {
                using var users = Users.CreateIndependent();
                using var documents = Documents.CreateIndependent();
                var actor = await Employee.GetCurrentWithRolesAsync(users, login, token);
                if (actor?.Id != employeeId) return null;
                var access = await TransactionAccess.ReadAsync(documents, actor, token);
                if (!access.CanBrowse) return null;
                var current = await new TransactionDirectory().GetAsync(documents, actor, access, row.Id, token);
                if (current is null || !Current()) return null;
                return new ClayPresenceAccess(actor.Id, actor.Name,
                    access.CanEdit && access.CanWriteGroup(actor, current.GroupId, current, current)
                        ? ClayPresenceActivity.Editing : ClayPresenceActivity.Viewing);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                return null;
            }
        });
        return _presenceTarget = target;
    }
}
