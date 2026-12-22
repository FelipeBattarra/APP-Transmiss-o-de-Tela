using System.Windows;
using Transmissao.Core.Net;
using Transmissao.Core.Security;

namespace Transmissao.App.Views;

public partial class PairingDialog : Window, IResultWindow
{
    public bool Result { get; private set; }

    public PairingDialog(PairingRequest request)
    {
        InitializeComponent();
        WindowHelpers.FitToScreen(this);
        Heading.Text = request.Incoming
            ? $"{request.RemoteName} quer se conectar a este PC"
            : $"Parear com {request.RemoteName}";
        CodeText.Text = request.Code;
        FingerprintText.Text = $"ID do outro PC: {Fingerprints.Short(request.RemoteFingerprint)}";
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        Result = true;
        Close();
    }

    private void Reject_Click(object sender, RoutedEventArgs e) => Close();
}
