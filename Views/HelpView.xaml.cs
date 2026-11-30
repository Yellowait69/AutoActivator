using System.Windows.Controls;

namespace AutoActivator.Gui.Views
{
    /// <summary>
    /// Logique d'interaction pour HelpView.xaml.
    /// Contient la documentation métier et technique structurée en 4 onglets :
    /// 0 = Activation (4 catégories C01/C05, Banque vs Broker, Pré-analyse SQL &amp; Filtres),
    /// 1 = Extraction SQL (DataGrid 9 colonnes, 4 états LISA/ELIA &amp; Passerelle anti-doublon),
    /// 2 = Comparaison (SOURCE vs TARGET &amp; Différences ignorées),
    /// 3 = Flux Broker en 2 passes (Pause avant D0, Garde-fou SCNTT0 &amp; Persistance D000/Q000).
    /// </summary>
    public partial class HelpView : UserControl
    {
        public HelpView()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Ouvre directement l'onglet thématique correspondant au module appelant (0..3).
        /// </summary>
        public void SelectTab(int index)
        {
            if (HelpTabControl != null && index >= 0 && index < HelpTabControl.Items.Count)
            {
                HelpTabControl.SelectedIndex = index;
            }
        }
    }
}
