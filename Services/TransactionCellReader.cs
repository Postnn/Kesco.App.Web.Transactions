using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Components.Grid;

namespace Kesco.App.Web.Transactions.Services;

/// <summary>Читает отображаемые значения операций для печати и Excel.</summary>
public sealed class TransactionCellReader : IClayGridCellReader
{
    /// <inheritdoc />
    public bool TryGetCellValue(IDetailRow row, ClayColumnMeta column, out object? value, out Type valueType)
    {
        if (row.Item is not TransactionSearchRow item)
        {
            value = null;
            valueType = typeof(string);
            return false;
        }
        value = column.ColumnId switch
        {
            0 => item.Id,
            1 => item.Date,
            2 => item.PersonBeforeName,
            3 => item.PersonAfterName,
            4 => item.ProjectBeforeName,
            5 => item.ProjectAfterName,
            6 => item.Amount is null ? null : $"{item.Amount:N2}{item.Unit}",
            7 => string.Join(" | ", new[] { item.BasisDocumentText, item.ProofDocumentText,
                item.ContractDocumentText, item.AnnexDocumentText }.Where(x => !string.IsNullOrWhiteSpace(x))),
            8 => item.AmountRub,
            9 => item.Description,
            10 => $"Кп.{item.ProjectBeforeName} / Дп.{item.ProjectAfterName}",
            11 => item.ProofDocumentNumber,
            12 => item.StoreBeforeName,
            13 => item.StoreAfterName,
            _ => null
        };
        valueType = column.ColumnId switch
        {
            0 => typeof(int),
            1 => typeof(DateTime?),
            8 => typeof(decimal?),
            _ => typeof(string)
        };
        return column.ColumnId is >= 0 and <= 13;
    }
}
