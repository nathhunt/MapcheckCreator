using System;

namespace SrsMcPsqa.Core.Services
{
    /// <summary>
    /// QA plans are only made for clinical plans calculated with the calculation model the template phantom is set up for
    /// (Settings: template phantom calculation model). The QA plans use the clinical plan's model, which is then that model.
    /// Eclipse doesn't always report a clinical plan's model (empty from every ESAPI route on the test system); then the
    /// check is made on the model each new QA plan inherits from it (<see cref="QaPlanBlockedReason"/>), and the plan is
    /// removed if it's wrong.
    /// </summary>
    public static class CalculationModelCheck
    {
        /// <summary>
        /// Why QA plans can't be made or recalculated for this clinical model, or null when they can (also when Eclipse didn't
        /// report the clinical model: <see cref="IsUnknown"/>; the QA plan's inherited model is checked instead).
        /// </summary>
        public static string? BlockedReason(string? phantomModel, string? clinicalModel)
        {
            phantomModel = phantomModel?.Trim() ?? "";
            clinicalModel = clinicalModel?.Trim() ?? "";
            if (phantomModel.Length == 0)
                return "Phantom calculation model not set (Settings).";
            if (clinicalModel.Length == 0) return null;
            if (!string.Equals(phantomModel, clinicalModel, StringComparison.OrdinalIgnoreCase))
                return $"Plan uses {clinicalModel}; the phantom is set up for {phantomModel}. Recalculate the plan with {phantomModel}.";
            return null;
        }

        /// <summary>Eclipse didn't report the clinical model: it's checked on each QA plan's inherited model instead.</summary>
        public static bool IsUnknown(string? clinicalModel) => string.IsNullOrWhiteSpace(clinicalModel);

        /// <summary>Why a QA plan with this (inherited) model can't be kept or recalculated, or null.</summary>
        public static string? QaPlanBlockedReason(string? phantomModel, string? qaPlanModel, string planId)
        {
            phantomModel = phantomModel?.Trim() ?? "";
            qaPlanModel = qaPlanModel?.Trim() ?? "";
            if (phantomModel.Length == 0) return BlockedReason(phantomModel, qaPlanModel);
            if (qaPlanModel.Length == 0)
                return $"'{planId}': calculation model not reported, so it can't be checked against {phantomModel}.";
            if (!string.Equals(phantomModel, qaPlanModel, StringComparison.OrdinalIgnoreCase))
                return $"'{planId}' uses {qaPlanModel}; the phantom is set up for {phantomModel}. Recalculate the clinical plan with {phantomModel}.";
            return null;
        }
    }
}
