using Avalonia.Data.Converters;
using nUpdate.Administration.TransferInterface;
using nUpdate.Administration.ViewModels;

namespace nUpdate.Administration.Views.Controls;

/// <summary>Converters the views use with <c>x:Static</c>.</summary>
public static class Converters
{
    /// <summary>A transfer protocol as the protocol picker names it.</summary>
    public static FuncValueConverter<TransferProtocol, string> ProtocolName { get; } =
        new(TransferProtocolNames.Display);
}
