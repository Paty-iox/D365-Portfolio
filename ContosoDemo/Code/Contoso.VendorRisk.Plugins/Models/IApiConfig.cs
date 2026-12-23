namespace Contoso.VendorRisk.Plugins.Models
{
    public interface IApiConfig
    {
        /// <summary>Fills in every setting that the JSON leaves out.</summary>
        void MergeWithDefaults();

        /// <summary>Returns what is wrong with the settings, or null when they can be used.</summary>
        string FindProblem();
    }
}
