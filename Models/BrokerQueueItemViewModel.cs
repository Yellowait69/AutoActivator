using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace AutoActivator.Models
{
    /// <summary>
    /// ViewModel réactif d'un contrat affiché dans le bandeau « File d'attente de reprise Broker (Pause avant D0) ».
    /// Applique la règle de sécurité des cases à cocher par défaut :
    /// - Coché par défaut pour WAITING_BROKER_WEB et MISSING_IN_SCNTT0_AFTER_D2 ;
    /// - Décoché par défaut pour PENDING_ASYNC_LISA_CREATION (D2 déjà exécuté) afin d'éviter un rejeu accidentel.
    /// </summary>
    public sealed class BrokerQueueItemViewModel : INotifyPropertyChanged
    {
        private PendingBrokerActivationItem _item;
        private bool _isSelected;
        private bool _isUiIdle = true;
        private readonly Action? _onSelectionChanged;

        public event PropertyChangedEventHandler? PropertyChanged;

        public BrokerQueueItemViewModel(
            PendingBrokerActivationItem item,
            bool? explicitSelection = null,
            Action? onSelectionChanged = null)
        {
            _item = item ?? throw new ArgumentNullException(nameof(item));
            _onSelectionChanged = onSelectionChanged;
            _isSelected = IsPendingAsyncLisa
                ? false
                : (explicitSelection ?? ComputeDefaultSelection(item));
        }

        public PendingBrokerActivationItem Item => _item;

        public string QueueKey => _item.QueueKey;

        public string Environment => _item.Environment;

        public string ContractFormatted372 =>
            !string.IsNullOrWhiteSpace(_item.ContractFormatted372)
                ? _item.ContractFormatted372
                : _item.ContractNoCnt9;

        public string ContractNoCnt9 =>
            string.IsNullOrWhiteSpace(_item.ContractNoCnt9) ? "-" : _item.ContractNoCnt9;

        public string DemandDisplay =>
            string.IsNullOrWhiteSpace(_item.DemandId) ? "-" : _item.DemandId;

        public string CategoryDisplay => _item.CategoryDisplay;

        public string CategoryVisualKind => _item.ProductCategory switch
        {
            ContractProductCategory.C01_Branch21 => "C01B21",
            ContractProductCategory.C01_Branch23 => "C01B23",
            ContractProductCategory.C05_WithoutFunds => "C05NoFunds",
            ContractProductCategory.C05_WithFunds => "C05WithFunds",
            _ => "Unknown"
        };

        public bool IsPendingAsyncLisa =>
            string.Equals(_item.LastStatus, "PENDING_ASYNC_LISA_CREATION", StringComparison.OrdinalIgnoreCase);

        public bool IsMissingInScnttAfterD2 =>
            _item.QueueState == PendingBrokerQueueState.MissingInScnttAfterD2 ||
            string.Equals(_item.LastStatus, "MISSING_IN_SCNTT0_AFTER_D2", StringComparison.OrdinalIgnoreCase);

        public string StatusVisualKind
        {
            get
            {
                if (IsPendingAsyncLisa)
                {
                    return "AsyncLisa";
                }

                if (IsMissingInScnttAfterD2)
                {
                    return "MissingScntt";
                }

                if (_item.QueueState == PendingBrokerQueueState.ResumeFailed)
                {
                    return "Failed";
                }

                return "Waiting";
            }
        }

        public string StatusBadgeText => StatusVisualKind switch
        {
            "AsyncLisa" => "D2 EXÉCUTÉ — ASYNC LISA",
            "MissingScntt" => "ABSENT SCNTT0 APRÈS D2",
            "Failed" => "ÉCHEC REPRISE",
            _ => "À ACTIVER WEB"
        };

        public string AttemptDisplay =>
            _item.ResumeAttemptCount <= 0
                ? "Passe 1 OK"
                : $"Tentative #{_item.ResumeAttemptCount.ToString(CultureInfo.InvariantCulture)}";

        public string DiagnosticText =>
            !string.IsNullOrWhiteSpace(_item.LastDiagnosticMessage)
                ? _item.LastDiagnosticMessage
                : _item.PreD0StepsSummary;

        public string ItemTooltip =>
            $"Contrat 3-7-2 : {ContractFormatted372} (NO_CNT : {ContractNoCnt9})\n" +
            $"Demande : {DemandDisplay} | UCON : {(string.IsNullOrWhiteSpace(_item.UconId) ? "-" : _item.UconId)}\n" +
            $"Profil : {CategoryDisplay} | Produit : {(string.IsNullOrWhiteSpace(_item.ProductCode) ? "-" : _item.ProductCode)}\n" +
            $"Fonds : {_item.FundsDisplay} | RunDate : {(string.IsNullOrWhiteSpace(_item.RunDate) ? "-" : _item.RunDate)}\n" +
            $"Passe 1 : {_item.PreD0StepsSummary}\n" +
            $"Reprise prévue : {_item.ResumeStepsPreview}\n" +
            $"Mis en pause : {_item.PausedAtDisplay} | {AttemptDisplay}\n" +
            $"Statut : {DiagnosticText}";

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                {
                    return;
                }

                _isSelected = value;
                OnPropertyChanged();
                _onSelectionChanged?.Invoke();
            }
        }

        public bool IsUiIdle
        {
            get => _isUiIdle;
            set
            {
                if (_isUiIdle == value)
                {
                    return;
                }

                _isUiIdle = value;
                OnPropertyChanged();
            }
        }

        public void UpdateModel(PendingBrokerActivationItem updatedItem)
        {
            ArgumentNullException.ThrowIfNull(updatedItem);
            bool wasAsyncLisa = IsPendingAsyncLisa;
            _item = updatedItem;

            // Si D2 vient de passer en création asynchrone LISA, décocher immédiatement par sécurité
            if (IsPendingAsyncLisa && !wasAsyncLisa && _isSelected)
            {
                _isSelected = false;
                OnPropertyChanged(nameof(IsSelected));
                _onSelectionChanged?.Invoke();
            }

            OnPropertyChanged(nameof(Item));
            OnPropertyChanged(nameof(ContractFormatted372));
            OnPropertyChanged(nameof(ContractNoCnt9));
            OnPropertyChanged(nameof(DemandDisplay));
            OnPropertyChanged(nameof(CategoryDisplay));
            OnPropertyChanged(nameof(CategoryVisualKind));
            OnPropertyChanged(nameof(IsPendingAsyncLisa));
            OnPropertyChanged(nameof(IsMissingInScnttAfterD2));
            OnPropertyChanged(nameof(StatusVisualKind));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(AttemptDisplay));
            OnPropertyChanged(nameof(DiagnosticText));
            OnPropertyChanged(nameof(ItemTooltip));
        }

        public static bool ComputeDefaultSelection(PendingBrokerActivationItem item)
        {
            if (string.Equals(item.LastStatus, "PENDING_ASYNC_LISA_CREATION", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return item.QueueState is PendingBrokerQueueState.WaitingBrokerWeb
                or PendingBrokerQueueState.MissingInScnttAfterD2
                or PendingBrokerQueueState.ResumeFailed;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
