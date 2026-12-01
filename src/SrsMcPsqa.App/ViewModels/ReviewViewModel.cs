using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SrsMcPsqa.App.Rendering;
using SrsMcPsqa.Core.Geometry;
using SrsMcPsqa.Core.Models;
using SrsMcPsqa.Core.Optimisation;
using SrsMcPsqa.Core.Services;
using Wpf.Ui.Controls;

namespace SrsMcPsqa.App.ViewModels
{
    /// <summary>A created and calculated QA plan.</summary>
    public sealed partial class QaPlanViewModel : ObservableObject
    {
        private readonly PlanningSession _session;
        private readonly OptimisationSettings _settings;
        private readonly double[]? _bestScores;

        public QaPlanViewModel(PlanningSession session, QaPlanResult result, PhantomImageInfo phantom,
            IReadOnlyList<PtvRowViewModel> assigned, IReadOnlyList<PtvRowViewModel> rows, CandidateAnalysis? analysis)
        {
            _session = session;
            _result = result;
            _newPlanId = result.PlanId;
            Phantom = phantom;
            AssignedRows = assigned;
            Rows = rows;
            _settings = (analysis?.Settings ?? session.OptimisationDefaults()).Clone();
            _settings.FineTuneInPlaneRangeMm = session.Settings.FineTuneInPlaneRangeMm;
            _settings.FineTuneNormalRangeMm = session.Settings.FineTuneNormalRangeMm;
            _bestScores = analysis?.Reference.BestScore;
            Clearance = new ClearanceViewModel(session);
            PreviewClearance = new ClearanceViewModel(session);
        }

        /// <summary>Gantry–couch clearance at the current position, and after the chosen move.</summary>
        public ClearanceViewModel Clearance { get; }
        public ClearanceViewModel PreviewClearance { get; }
        /// <summary>The clearance to show: after the chosen move when there is one, else at the current position.</summary>
        public ClearanceViewModel ShownClearance => CanPreview ? PreviewClearance : Clearance;

        public PhantomImageInfo Phantom { get; }
        public PlanningSession Session => _session;

        // Plans found from an earlier session (FindExisting).
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(OriginText))] private bool _isFromEarlierSession;
        /// <summary>QA beams no longer match the clinical plan (flag only).</summary>
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(OriginText))] private bool _isOutOfDate;
        /// <summary>In a completed course: shown, not changed.</summary>
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(OriginText), nameof(CanChange), nameof(CanRename))] private bool _isReadOnly;
        [ObservableProperty] private string _notes = "";
        public bool CanChange => !IsReadOnly;
        public string OriginText => string.Join(" · ", new[]
        {
            IsFromEarlierSession ? "earlier session" : null,
            IsReadOnly ? "read-only" : null,
            IsOutOfDate ? "OUT OF DATE" : null,
        }.Where(t => t != null));

        /// <summary>Fine-tune suggestion for this plan (null until checked).</summary>
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasFineTune), nameof(FineTuneBadge), nameof(MoveState), nameof(MoveSymbol),
            nameof(MoveBrush), nameof(MoveTooltip), nameof(HasMoveSymbol))] private FineTuneRowViewModel? _fineTune;

        /// <summary>Fine-tune state for the plan list symbol: None (not checked), Pending (move chosen), Available (better position found, not used), Best.</summary>
        public string MoveState => FineTune == null ? "None" : FineTune.WillMove ? "Pending" : FineTune.HasSuggestion ? "Available" : "Best";
        public bool HasMoveSymbol => MoveState != "None";
        public SymbolRegular MoveSymbol => MoveState == "Best" ? SymbolRegular.Target24 : SymbolRegular.ArrowMove24;
        public System.Windows.Media.Brush MoveBrush => MoveState switch
        {
            "Pending" => Infrastructure.StatusBrushConverter.Caution,
            "Best" => Infrastructure.StatusBrushConverter.Good,
            _ => GreyBrush,
        };
        public string MoveTooltip => MoveState switch
        {
            "Pending" => "Move pending: " + FineTune!.ChosenMoveShort,
            "Available" => "Better position found, not used",
            "Best" => "Already at the best position",
            _ => "",
        };
        private static readonly System.Windows.Media.Brush GreyBrush = Frozen(System.Windows.Media.Color.FromRgb(0x8A, 0x8A, 0x8A));
        private static System.Windows.Media.Brush Frozen(System.Windows.Media.Color c) { var b = new System.Windows.Media.SolidColorBrush(c); b.Freeze(); return b; }
        public bool HasFineTune => FineTune != null;

        /// <summary>Short fine-tune state for the plan list.</summary>
        public string FineTuneBadge => FineTune?.WillMove == true ? "→ " + FineTune.ChosenMoveShort
            : Iterations > 0 ? $"fine-tuned ×{Iterations}" : "";

        /// <summary>Compact shift for the plan list ("at origin" for the 5×5).</summary>
        public string IsoCompact => IsReferenceField ? "at origin" : ShiftLabels.Compact(IsoFromOrigin);
        public string CalcIcon => CalcOk ? "✓" : "✗";

        partial void OnIterationsChanged(int value) => OnPropertyChanged(nameof(FineTuneBadge));
        partial void OnFineTuneChanged(FineTuneRowViewModel? value) { ShowPreview = true; _ = UpdatePreviewAsync(); }
        public void NotifyFineTuneChanged()
        {
            foreach (var p in new[] { nameof(FineTuneBadge), nameof(MoveState), nameof(MoveSymbol), nameof(MoveBrush), nameof(MoveTooltip), nameof(HasMoveSymbol) })
                OnPropertyChanged(p);
            _ = UpdatePreviewAsync();
        }

        /// <summary>QA isocentre relative to the MapCHECK user origin (anatomical directions).</summary>
        public Vec3 IsoFromOrigin => Isocentre - Phantom.UserOrigin;
        public string IsoFromOriginText => ShiftLabels.Describe(IsoFromOrigin);

        /// <summary>QA isocentre relative to the MapCHECK user origin after the chosen fine-tune move (null when nothing moves).</summary>
        public Vec3? PreviewIsoFromOrigin => CanPreview && FineTune?.NewIsocentre(out _) is Vec3 iso ? iso - Phantom.UserOrigin : (Vec3?)null;
        public string StatusLine => !CalcOk ? "✗ Calculation failed"
            : IsReferenceField ? $"✓ Calculated, {ReferenceField.MonitorUnits:0} MU per field" : "✓ Calculated with the clinical MUs";
        public IReadOnlyList<PtvRowViewModel> AssignedRows { get; }
        public IReadOnlyList<PtvRowViewModel> Rows { get; }
        public ObservableCollection<MetricRowViewModel> Metrics { get; } = new ObservableCollection<MetricRowViewModel>();

        [ObservableProperty] [NotifyPropertyChangedFor(nameof(PlanId), nameof(Isocentre), nameof(ArrayCentre), nameof(IsoText), nameof(ArrayText), nameof(CalcText), nameof(CalcOk), nameof(WarningsText), nameof(HasWarnings), nameof(IsoFromOriginText), nameof(IsoFromOrigin), nameof(StatusLine), nameof(IsoCompact), nameof(CalcIcon))]
        private QaPlanResult _result;
        [ObservableProperty] private bool _isChecked;
        [ObservableProperty] private int _iterations;
        [ObservableProperty] private PlaneScene? _scene;
        [ObservableProperty] private PlaneOverlay? _overlay;
        [ObservableProperty] private bool _showDiodes = true;

        public string PlanId => Result.PlanId;
        public string CourseId => Result.CourseId;

        /// <summary>Plan ID being typed in the rename box (applied by Rename).</summary>
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanRename))] private string _newPlanId = "";
        public bool CanRename => CanChange && NewPlanId.Trim().Length > 0 && NewPlanId.Trim() != PlanId;
        partial void OnResultChanged(QaPlanResult value) => NewPlanId = value.PlanId;

        /// <summary>After Eclipse renamed the plan.</summary>
        public void ApplyRename(string newId)
        {
            Result.PlanId = newId;
            NewPlanId = newId;
            foreach (var p in new[] { nameof(PlanId), nameof(Header), nameof(PanelTitle), nameof(CanRename) }) OnPropertyChanged(p);
        }

        /// <summary>The 5×5 constancy field plan: dose on the array only (no PTVs, shift, clearance or fine-tune).</summary>
        public bool IsReferenceField => Result.IsReferenceField;
        public bool IsQaPlan => !IsReferenceField;
        public string ReferenceText => IsReferenceField
            ? $"5 × 5 cm, {ReferenceField.MonitorUnits:0} MU per energy, gantry {ReferenceField.GantryAngle(Orientation):0}°, at the origin."
            : "";
        public string PanelTitle => IsReferenceField ? Header : "Fine-tune " + Header;
        public ArrayOrientation Orientation => Result.Orientation;
        public Vec3 Isocentre => Result.Isocentre;
        public Vec3 ClinicalIso => _session.ClinicalPlan!.Isocentre;

        /// <summary>QA dose is one fraction: compare with Rx per fraction.</summary>
        public int Fractions => Math.Max(1, _session.ClinicalPlan?.Fractions ?? 1);
        private double RxScale => 1.0 / Fractions;
        public string Header => IsReferenceField ? PlanId : $"{PlanId} · {Orientation.Label()}";
        public string AssignedText => IsReferenceField
            ? $"G{ReferenceField.GantryAngle(Orientation):0}° · {ReferenceField.MonitorUnits:0} MU per energy"
            : string.Join(", ", AssignedRows.Select(r => r.Id));

        /// <summary>Patient point on the array centre.</summary>
        public Vec3 ArrayCentre => IsoGeometry.ArrayCentreInPatient(Phantom.UserOrigin, ClinicalIso, Isocentre);

        public string IsoText => "QA isocentre from MapCHECK user origin: " + IsoFromOriginText;
        public string ArrayText => "Array centre in patient: " + ArrayCentre;
        public bool CalcOk => Result.CalculationSucceeded && Result.Dose != null;
        public string CalcText => !CalcOk ? "Calculation failed: " + string.Join(" ", Result.Messages)
            : IsReferenceField ? $"Dose calculated, {ReferenceField.MonitorUnits:0} MU per field." : "Dose calculated with the clinical MUs.";

        /// <summary>Warnings Eclipse reported when calculating this plan (empty if none).</summary>
        public string WarningsText => string.Join(Environment.NewLine, Result.Messages.Where(m => m.StartsWith("Eclipse warning") || m.StartsWith("Eclipse error")));
        public bool HasWarnings => WarningsText.Length > 0;

        partial void OnShowDiodesChanged(bool value) => UpdateOverlay();

        // Calculated view (current position) and, when a move is chosen, an approximate preview after the move.
        private DoseGrid? _patientDose;
        private (PlaneScene Scene, List<MetricRowViewModel> Metrics, Vec3 Centre)? _current, _preview;
        private int _previewVersion;

        /// <summary>Show the preview of the chosen move instead of the calculated position.</summary>
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowingPreview), nameof(MetricsCaption), nameof(ShowCurrent))] private bool _showPreview = true;
        public bool ShowCurrent { get => !ShowPreview; set => ShowPreview = !value; }
        public bool CanPreview => FineTune?.WillMove == true;
        public bool ShowingPreview => ShowPreview && CanPreview && _preview != null;
        public string MetricsCaption => IsReferenceField ? "" : ShowingPreview
            ? "Preview after the move (approximate). Rx per fraction."
            : "Rx per fraction.";

        partial void OnShowPreviewChanged(bool value) => ApplyDisplay();

        /// <summary>Recompute metrics and the 2D view from the calculated dose (in patient coordinates).</summary>
        public async Task RefreshAsync()
        {
            _preview = null;
            if (!CalcOk) { _current = null; _patientDose = null; Metrics.Clear(); Scene = null; Overlay = null; return; }
            if (IsReferenceField)
            {
                // Dose on the array only; the field is at the origin, so the array centre maps to the clinical iso.
                _patientDose = QaPlanRequests.DoseInPatientFrame(Result.Dose!, Isocentre, ClinicalIso);
                _current = await BuildViewAsync(ArrayCentre, $"{PlanId} · 5×5 constancy field, gantry {ReferenceField.GantryAngle(Orientation):0}° · calculated dose on the array", null);
                Infrastructure.Log.Info($"{PlanId} (5×5 constancy, {Orientation.Label()}): iso {Infrastructure.Diagnostics.Vec(Isocentre)}, " +
                    $"max dose on the array {_current.Value.Item1.DoseMaxGy:0.000} Gy" + (HasWarnings ? $"; Eclipse: {WarningsText.Replace(Environment.NewLine, " | ")}" : ""));
                ApplyDisplay();
                return;
            }
            Clearance.Update(IsoFromOrigin);
            _patientDose = QaPlanRequests.DoseInPatientFrame(Result.Dose!, Isocentre, ClinicalIso);
            _current = await BuildViewAsync(ArrayCentre, $"{PlanId} · {Orientation.Label()} · calculated QA dose on the array plane", null);
            Infrastructure.Log.Info($"{PlanId} ({Orientation.Label()}): iso {Infrastructure.Diagnostics.Vec(Isocentre)}, from MapCHECK origin {IsoFromOriginText}; " +
                $"Rx per fraction ({Fractions} fx); calculated metrics: " + string.Join("; ", _current.Value.Metrics.Select(m =>
                $"{m.Id} area {m.Area} mm², diodes {m.Diodes} (≥Rx {m.DiodesAtRx}), J {m.Score}")) +
                (HasWarnings ? $"; Eclipse: {WarningsText.Replace(Environment.NewLine, " | ")}" : ""));
            await UpdatePreviewAsync();
        }

        private async Task<(PlaneScene, List<MetricRowViewModel>, Vec3)> BuildViewAsync(Vec3 centre, string caption, string? banner)
        {
            var dose = _patientDose!;
            var plane = new ArrayPlane(Orientation, centre);
            var rows = IsReferenceField ? (IReadOnlyList<PtvRowViewModel>)Array.Empty<PtvRowViewModel>() : Rows;
            var settings = _settings;
            var best = _bestScores;
            double rxScale = RxScale;
            double? referenceGy = IsReferenceField ? null : _session.ReferenceGy * rxScale; // QA dose is one fraction; 5×5: maximum
            var built = await Task.Run(() =>
            {
                var targets = rows.Select(r => r.ToTarget(rxScale)).ToList();
                // No PTVs (the 5×5 constancy plan): just the dose on the array, no scoring.
                PlaneEvaluation? eval = null;
                if (targets.Count > 0)
                {
                    var model = new PlanningModel(targets, dose);
                    var reference = best != null && best.Length == targets.Count ? new CoverageReference(best, new bool[targets.Count]) : null;
                    eval = model.Evaluate(plane, settings, reference);
                }
                var scene = PlaneRenderBuilder.BuildScene(plane.Orientation, plane.Depth, plane.U, plane.V, dose,
                    rows.Select(r => (r.ToTarget(rxScale), r.Colour)).ToList(), calculated: banner == null, caption, referenceGy);
                scene.Banner = banner;
                return (eval, scene);
            });
            if (built.eval == null) return (built.scene, new List<MetricRowViewModel>(), centre);
            var metrics = built.eval.Targets.Where(t => t.AreaInSquare > 0 || AssignedRows.Any(a => a.Id == t.TargetId))
                .Select(m => new MetricRowViewModel(m, rows[m.TargetIndex].Brush)).ToList();
            return (built.scene, metrics, centre);
        }

        /// <summary>Rebuild the preview for the chosen fine-tune move (called when the choice or the custom move changes).</summary>
        public async Task UpdatePreviewAsync()
        {
            int version = ++_previewVersion;
            OnPropertyChanged(nameof(CanPreview));
            OnPropertyChanged(nameof(ShownClearance));
            OnPropertyChanged(nameof(PreviewIsoFromOrigin));
            if (PreviewIsoFromOrigin is Vec3 previewIso) PreviewClearance.Update(previewIso);
            _preview = null;
            var iso = FineTune?.NewIsocentre(out _);
            if (_patientDose != null && CanPreview && iso != null)
            {
                var centre = IsoGeometry.ArrayCentreInPatient(Phantom.UserOrigin, ClinicalIso, iso.Value);
                var view = await BuildViewAsync(centre,
                    $"{PlanId} · {Orientation.Label()} · after moving the array {FineTune!.ChosenMoveShort}",
                    "PREVIEW (approximate)");
                if (version != _previewVersion) return; // a newer change is being built
                _preview = view;
            }
            ApplyDisplay();
        }

        private void ApplyDisplay()
        {
            var v = ShowPreview && CanPreview && _preview != null ? _preview : _current;
            Metrics.Clear();
            if (v == null) { Scene = null; Overlay = null; }
            else
            {
                foreach (var m in v.Value.Metrics) Metrics.Add(m);
                Scene = v.Value.Scene;
                UpdateOverlay();
            }
            OnPropertyChanged(nameof(ShowingPreview));
            OnPropertyChanged(nameof(MetricsCaption));
        }

        private void UpdateOverlay()
        {
            var v = ShowPreview && CanPreview && _preview != null ? _preview : _current;
            if (Scene == null || v == null) { Overlay = null; return; }
            var c = v.Value.Centre;
            var overlay = PlaneRenderBuilder.BuildOverlay(Scene, Orientation.U(c), Orientation.V(c), _settings.UsableHalfWidth, ShowDiodes);
            // In the preview, outline where the array is now (the calculated position).
            if (ShowingPreview) overlay.GhostArray = (Orientation.U(ArrayCentre), Orientation.V(ArrayCentre));
            Overlay = overlay;
        }

        public FineTuneProposal Propose()
        {
            var targets = AssignedRows.Select(r => r.ToTarget(RxScale)).ToList();
            double[]? best = _bestScores == null ? null : AssignedRows.Select(r => Rows.ToList().IndexOf(r)).Select(i => i >= 0 ? _bestScores[i] : 0).ToArray();
            return FineTuneOptimizer.Propose(QaPlanRequests.FineTune(Result, ClinicalIso, Phantom, targets, best), _settings);
        }
    }

    public enum FineTuneDecision { Accept, Edit, Discard }

    /// <summary>One PTV in the fine-tune prediction table.</summary>
    public sealed class PredictedRow
    {
        public PredictedRow(string id, string diodes, string score) { Id = id; Diodes = diodes; Score = score; }
        public string Id { get; }
        public string Diodes { get; }
        public string Score { get; }
    }

    /// <summary>One row of the fine-tune proposal table.</summary>
    public sealed partial class FineTuneRowViewModel : ObservableObject
    {
        public FineTuneRowViewModel(QaPlanViewModel plan, FineTuneProposal proposal)
        {
            Plan = plan; Proposal = proposal;
            Threshold = plan.Session.Settings.ShiftThresholdMm;
            RoundTo = plan.Session.Settings.ShiftRoundToMm;
            var m = SuggestedMove;
            _customX = m.X.ToString("0.0#", CultureInfo.InvariantCulture);
            _customY = m.Y.ToString("0.0#", CultureInfo.InvariantCulture);
            _customZ = m.Z.ToString("0.0#", CultureInfo.InvariantCulture);
            _decision = HasSuggestion ? FineTuneDecision.Accept : FineTuneDecision.Discard;
        }

        /// <summary>Changes in position smaller than this (mm, per axis) are rounded to zero (Settings: shift threshold).</summary>
        public double Threshold { get; }

        /// <summary>The resulting shift from the MapCHECK origin is rounded to the nearest multiple of this (mm; 0 = off).</summary>
        public double RoundTo { get; }

        /// <summary>
        /// The array move actually applied for a wanted move: components below the threshold become 0, and the new shift
        /// from the MapCHECK origin is rounded.
        /// </summary>
        private Vec3 RoundedMove(Vec3 wanted) => ShiftRounding.FineTuneMove(Plan.IsoFromOrigin, wanted, Threshold, RoundTo);

        /// <summary>The optimiser's array move, rounded (see <see cref="RoundedMove"/>).</summary>
        public Vec3 SuggestedMove => RoundedMove(Proposal.ArrayMoveRelativeToPatient);

        public static IReadOnlyList<FineTuneDecision> Decisions { get; } = new[] { FineTuneDecision.Accept, FineTuneDecision.Edit, FineTuneDecision.Discard };

        public QaPlanViewModel Plan { get; }
        public FineTuneProposal Proposal { get; }

        [ObservableProperty] [NotifyPropertyChangedFor(nameof(ResultText), nameof(IsEditing), nameof(UseSuggested), nameof(UseCustom), nameof(KeepCurrent), nameof(WillMove), nameof(ChosenMoveShort))]
        private FineTuneDecision _decision;
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(ResultText), nameof(WillMove), nameof(ChosenMoveShort))] private string _customX;
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(ResultText), nameof(WillMove), nameof(ChosenMoveShort))] private string _customY;
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(ResultText), nameof(WillMove), nameof(ChosenMoveShort))] private string _customZ;

        partial void OnDecisionChanged(FineTuneDecision value) => Plan.NotifyFineTuneChanged();
        partial void OnCustomXChanged(string value) => Plan.NotifyFineTuneChanged();
        partial void OnCustomYChanged(string value) => Plan.NotifyFineTuneChanged();
        partial void OnCustomZChanged(string value) => Plan.NotifyFineTuneChanged();

        // Radio buttons.
        public bool UseSuggested { get => Decision == FineTuneDecision.Accept; set { if (value) Decision = FineTuneDecision.Accept; } }
        public bool UseCustom { get => Decision == FineTuneDecision.Edit; set { if (value) Decision = FineTuneDecision.Edit; } }
        public bool KeepCurrent { get => Decision == FineTuneDecision.Discard; set { if (value) Decision = FineTuneDecision.Discard; } }

        public bool HasSuggestion => Proposal.Improves && SuggestedMove.Length >= 0.05;

        /// <summary>True when applying would move this plan's isocentre.</summary>
        public bool WillMove
        {
            get
            {
                var iso = NewIsocentre(out var error);
                return error == null && iso != null && (iso.Value - Plan.Isocentre).Length > 1e-6;
            }
        }

        /// <summary>The chosen array move, e.g. "Left 0.3 mm, Ant 0.0 mm, Sup 0.0 mm".</summary>
        public string ChosenMoveShort
        {
            get
            {
                var iso = NewIsocentre(out var error);
                if (error != null || iso == null) return "";
                return ShiftLabels.Compact(IsoGeometry.ArrayCentreInPatient(Plan.Phantom.UserOrigin, Plan.ClinicalIso, iso.Value) - Plan.ArrayCentre);
            }
        }

        public string SuggestionHeadline => HasSuggestion
            ? "Move array " + ShiftLabels.Compact(SuggestedMove)
            : Proposal.Improves
                ? string.Format(CultureInfo.InvariantCulture, "No worthwhile change (< {0:0.#} mm)", Threshold)
                : "Already at the best position";

        /// <summary>Predicted change per PTV (table rows).</summary>
        public IReadOnlyList<PredictedRow> PredictedRows => Proposal.Predicted.Targets.Zip(Proposal.Current.Targets, (p, c) =>
            new PredictedRow(p.TargetId + (p.Clipped ? " ◐" : ""), $"{c.DiodesAtOrAboveRx} → {p.DiodesAtOrAboveRx}",
                string.Format(CultureInfo.InvariantCulture, "{0:0.00} → {1:0.00}", c.Score, p.Score))).ToList();

        public bool IsEditing => Decision == FineTuneDecision.Edit;
        public string PlanId => Plan.PlanId;
        public string CurrentText => Plan.ArrayCentre.ToString();

        public string ProposedText => Proposal.ArrayMoveRelativeToPatient.Length < 0.05 ? "No change suggested" : Proposal.ArrayMoveDescription;

        public string PredictedText
        {
            get
            {
                var parts = Proposal.Predicted.Targets.Zip(Proposal.Current.Targets, (p, c) =>
                    string.Format(CultureInfo.InvariantCulture, "{0}: J {1:0.000}→{2:0.000}, ≥Rx diodes {3}→{4}{5}",
                        p.TargetId, c.Score, p.Score, c.DiodesAtOrAboveRx, p.DiodesAtOrAboveRx, p.Clipped ? " (clipped)" : ""));
                return string.Format(CultureInfo.InvariantCulture, "ΣJ {0:0.000} → {1:0.000} (predicted)\n", Proposal.CurrentObjective, Proposal.PredictedObjective)
                       + string.Join("\n", parts);
            }
        }

        /// <summary>New QA isocentre for this row's decision, or null for Discard / invalid input.</summary>
        public Vec3? NewIsocentre(out string? error)
        {
            error = null;
            switch (Decision)
            {
                case FineTuneDecision.Accept:
                    // The suggested move, rounded; array moves by m → isocentre moves by −m.
                    return Plan.Isocentre + IsoGeometry.IsoShiftForArrayMove(Plan.ArrayCentre, Plan.ArrayCentre + SuggestedMove);
                case FineTuneDecision.Edit:
                    if (!TryParse(CustomX, out var x) || !TryParse(CustomY, out var y) || !TryParse(CustomZ, out var z))
                    {
                        error = $"{PlanId}: enter the array move as numbers in mm.";
                        return null;
                    }
                    var move = RoundedMove(new Vec3(x, y, z));
                    if (Math.Abs(x) > 50 || Math.Abs(y) > 50 || Math.Abs(z) > 50)
                    {
                        error = $"{PlanId}: moves larger than 50 mm are not allowed here.";
                        return null;
                    }
                    // Array moves by m relative to the patient → isocentre moves by −m.
                    return Plan.Isocentre + IsoGeometry.IsoShiftForArrayMove(Plan.ArrayCentre, Plan.ArrayCentre + move);
                default:
                    return null;
            }
        }

        public string ResultText
        {
            get
            {
                // Only errors: the new shift is on the "After the move" card.
                NewIsocentre(out var error);
                return error ?? "";
            }
        }

        private static bool TryParse(string s, out double v) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
    }

    /// <summary>Screen 4: calculated QA plans, fine-tuning, deletion.</summary>
    public sealed partial class ReviewViewModel : PageViewModel
    {
        public ReviewViewModel(ShellViewModel shell) : base(shell, "Review & fine-tune", SymbolRegular.CheckmarkCircle24, 4)
        {
            QaPlans.CollectionChanged += (_, __) => NotifyFooter();
        }

        public ObservableCollection<QaPlanViewModel> QaPlans => Session.QaPlans;

        [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelection))] private QaPlanViewModel? _selectedQaPlan;
        [ObservableProperty] private bool _isChecking;

        public bool HasSelection => SelectedQaPlan != null;

        /// <summary>Plans whose chosen fine-tune option moves the isocentre.</summary>
        public IReadOnlyList<QaPlanViewModel> PendingPlans => QaPlans.Where(p => p.FineTune?.WillMove == true).ToList();
        public int PendingCount => PendingPlans.Count;
        public bool HasPending => PendingCount > 0;
        public bool AnyChecked => QaPlans.Any(p => p.HasFineTune);

        public string ApplyButtonText => PendingCount == 1 ? "Move isocentre and recalculate 1 plan" : $"Move isocentres and recalculate {PendingCount} plans";

        public string FooterHint => QaPlans.Count == 0 ? "No QA plans yet."
            : HasPending ? $"{PendingCount} plan(s) will be moved: " + string.Join(", ", PendingPlans.Select(p => p.PlanId)) + ". Plans set to 'Keep' stay as they are."
            : AnyChecked ? ""
            : "";

        private void NotifyFooter()
        {
            foreach (var p in new[] { nameof(PendingPlans), nameof(PendingCount), nameof(HasPending), nameof(AnyChecked), nameof(ApplyButtonText), nameof(FooterHint) })
                OnPropertyChanged(p);
        }

        public override void OnNavigatedTo()
        {
            if (SelectedQaPlan == null || !QaPlans.Contains(SelectedQaPlan)) SelectedQaPlan = QaPlans.FirstOrDefault();
            NotifyFooter();
        }

        [RelayCommand]
        private Task CheckSelectedAsync() => SelectedQaPlan == null ? Task.CompletedTask : CheckAsync(new[] { SelectedQaPlan });

        [RelayCommand]
        private Task CheckAllAsync() => CheckAsync(QaPlans.ToList());

        private async Task CheckAsync(IReadOnlyList<QaPlanViewModel> candidates)
        {
            var plans = candidates.Where(p => p.CalcOk && !p.IsReferenceField).ToList();
            if (plans.Count == 0) return;
            IsChecking = true;
            try
            {
                var proposals = await Shell.ComputeAsync("Fine-tune", () => plans.Select(p => (p, prop: p.Propose())).ToList());
                if (proposals == null) return;
                foreach (var (p, prop) in proposals)
                {
                    Infrastructure.Log.Info(string.Format(CultureInfo.InvariantCulture,
                        "Fine-tune {0}: optimiser move {1} (objective {2:0.000} -> {3:0.000}, improves {4}); per PTV: {5}",
                        p.PlanId, prop.ArrayMoveDescription, prop.CurrentObjective, prop.PredictedObjective, prop.Improves,
                        string.Join("; ", prop.Predicted.Targets.Zip(prop.Current.Targets, (a, c) =>
                            $"{a.TargetId} ≥Rx diodes {c.DiodesAtOrAboveRx}->{a.DiodesAtOrAboveRx}, J {c.Score:0.000}->{a.Score:0.000}"))));
                    var row = new FineTuneRowViewModel(p, prop);
                    row.PropertyChanged += (_, __) => NotifyFooter();
                    p.FineTune = row;
                }
            }
            finally
            {
                IsChecking = false;
                NotifyFooter();
            }
        }

        [RelayCommand]
        private async Task ApplyAsync()
        {
            if (Session.CalculationModelBlockedReason is string why) { Session.Dialogs.ShowInfo("Can't recalculate QA plans", why); return; }
            var moves = new List<(QaPlanViewModel Plan, Vec3 Iso)>();
            foreach (var p in QaPlans.Where(p => p.FineTune != null && !p.IsReadOnly))
            {
                var iso = p.FineTune!.NewIsocentre(out var error);
                if (error != null) { SelectedQaPlan = p; Session.Dialogs.ShowInfo("Check the array move", error); return; }
                if (iso != null && (iso.Value - p.Isocentre).Length > 1e-6) moves.Add((p, iso.Value));
            }
            if (moves.Count == 0) { Session.Dialogs.ShowInfo("Nothing to apply", "No plan is set to move."); return; }
            var dialogRows = moves.Select(m => new Infrastructure.DialogRow(m.Plan.PlanId, "array " + m.Plan.FineTune!.ChosenMoveShort,
                m.Plan.PreviewClearance.RowValue, m.Plan.PreviewClearance.RowStatus)).ToList();
            if (!Session.Dialogs.Confirm("Move and recalculate", "", "Move and recalculate", rows: dialogRows,
                    note: moves.Any(m => m.Plan.PreviewClearance.HasProblem) ? "Couch clearance after the move is shown in colour." : null)) return;

            await Shell.RunAsync($"Moving isocentre and recalculating {moves.Count} plan(s)", async (pr, ct) =>
            {
                pr.ExpectPlans(moves.Select(m => (m.Plan.PlanId, "move isocentre and recalculate")));
                foreach (var (plan, iso) in moves)
                {
                    ct.ThrowIfCancellationRequested();
                    pr.AddLog($"{plan.PlanId}: move isocentre, recalculate");
                    Infrastructure.Log.Info($"{plan.PlanId}: decision {plan.FineTune?.Decision}; array move {plan.FineTune?.ChosenMoveShort}; " +
                        $"iso {Infrastructure.Diagnostics.Vec(plan.Isocentre)} -> {Infrastructure.Diagnostics.Vec(iso)}; clearance after: {plan.PreviewClearance.Summary}");
                    var region = QaPlanRequests.DoseRegion(plan.Orientation, plan.Phantom.UserOrigin);
                    QaPlanResult result;
                    try { result = await Session.Service.MoveIsocentreAsync(plan.CourseId, plan.PlanId, iso, region, pr.Reporter, ct, pr.Events); }
                    catch { pr.CompletePlan(plan.PlanId, success: false); throw; }
                    pr.CompletePlan(plan.PlanId, result.CalculationSucceeded);
                    if (!result.CalculationSucceeded) pr.HasErrors = true;
                    plan.Result = result;
                    plan.Iterations++;
                    plan.FineTune = null;
                    await plan.RefreshAsync();
                }
            }, keepOpenOnSuccess: true);
            NotifyFooter();
        }

        /// <summary>
        /// Loads (read-only) the QA plans this app made earlier for the loaded clinical plan, found by their Comment tag in
        /// all the patient's courses. Only on request. Returns the number of plans added.
        /// </summary>
        public async Task<int> FindExistingAsync()
        {
            int added = 0;
            await Shell.RunAsync("Finding existing QA plans", async (pr, ct) =>
            {
                pr.BeginStep("Searching the patient's courses for this plan's QA plans...");
                var found = await Session.Service.FindExistingQaPlansAsync(pr.Reporter, ct);
                var rows = Session.Ptvs.Where(r => r.Info.Mask != null).ToList();
                foreach (var e in found)
                {
                    if (QaPlans.Any(p => string.Equals(p.CourseId, e.Result.CourseId, StringComparison.OrdinalIgnoreCase)
                                         && string.Equals(p.PlanId, e.Result.PlanId, StringComparison.OrdinalIgnoreCase))) continue;
                    var notes = e.Notes.ToList();
                    var assigned = new List<PtvRowViewModel>();
                    foreach (var id in e.AssignedPtvIds)
                    {
                        var row = rows.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
                        if (row != null) assigned.Add(row);
                        else notes.Add($"PTV '{id}' (in the plan's tag) isn't in the clinical structure set.");
                    }
                    if (!Session.Phantoms.ContainsKey(e.Result.Orientation)) Session.Phantoms[e.Result.Orientation] = e.Phantom;
                    var qa = new QaPlanViewModel(Session, e.Result, e.Phantom, assigned, rows, null)
                    {
                        IsFromEarlierSession = true, IsOutOfDate = !e.MatchesClinicalPlan, IsReadOnly = e.InCompletedCourse,
                        Notes = string.Join(Environment.NewLine, notes),
                    };
                    Session.QaPlans.Add(qa);
                    await qa.RefreshAsync();
                    added++;
                    pr.AddLog($"{e.Result.CourseId}/{e.Result.PlanId}: loaded{(e.MatchesClinicalPlan ? "" : " (out of date)")}.");
                }
                pr.AddLog(found.Count == 0 ? "No QA plans found for this plan." : $"{found.Count} found, {added} added.");
            }, keepOpenOnSuccess: true);
            if (SelectedQaPlan == null) SelectedQaPlan = QaPlans.FirstOrDefault();
            NotifyFooter();
            return added;
        }

        [RelayCommand]
        private async Task FindExistingPlansAsync() => await FindExistingAsync();

        /// <summary>Recalculate the selected plan where it is (e.g. a plan whose calculation was stopped).</summary>
        [RelayCommand]
        private async Task RecalculateSelectedAsync()
        {
            var plan = SelectedQaPlan;
            if (plan == null || plan.IsReadOnly) return;
            if (Session.CalculationModelBlockedReason is string why) { Session.Dialogs.ShowInfo("Can't recalculate QA plans", why); return; }
            if (!Session.Dialogs.Confirm("Recalculate", $"Recalculate {plan.PlanId}?", "Recalculate")) return;
            await Shell.RunAsync($"Recalculating {plan.PlanId}", async (pr, ct) =>
            {
                pr.ExpectPlans(new[] { (plan.PlanId, "recalculate") });
                var region = QaPlanRequests.DoseRegion(plan.Orientation, plan.Phantom.UserOrigin);
                QaPlanResult result;
                try { result = await Session.Service.MoveIsocentreAsync(plan.CourseId, plan.PlanId, plan.Isocentre, region, pr.Reporter, ct, pr.Events); }
                catch { pr.CompletePlan(plan.PlanId, success: false); throw; }
                pr.CompletePlan(plan.PlanId, result.CalculationSucceeded);
                plan.Result = result;
                await plan.RefreshAsync();
            }, keepOpenOnSuccess: true);
        }

        [RelayCommand]
        private async Task RenameSelectedAsync()
        {
            var plan = SelectedQaPlan;
            if (plan == null || !plan.CanRename) return;
            string oldId = plan.PlanId, newId = plan.NewPlanId.Trim();
            if (newId.Length > Core.Models.QaPlanNaming.MaxIdLength)
            {
                Session.Dialogs.ShowInfo("Rename", $"{Core.Models.QaPlanNaming.MaxIdLength} characters at most.");
                return;
            }
            bool ok = await Shell.RunAsync($"Renaming {oldId}", async (pr, ct) =>
            {
                pr.BeginStep($"{oldId} → {newId}");
                await Session.Service.RenameQaPlanAsync(plan.CourseId, oldId, newId, ct);
            });
            if (ok) { plan.ApplyRename(newId); Infrastructure.Log.Info($"Renamed {plan.CourseId}/{oldId} to {newId}."); }
            else plan.NewPlanId = oldId;
        }

        [RelayCommand]
        private Task DeleteSelectedAsync() => SelectedQaPlan == null || SelectedQaPlan.IsReadOnly ? Task.CompletedTask : DeleteAsync(new List<QaPlanViewModel> { SelectedQaPlan });

        [RelayCommand]
        private Task DeleteAllAsync() => DeleteAsync(QaPlans.Where(p => !p.IsReadOnly).ToList());

        private async Task DeleteAsync(List<QaPlanViewModel> plans)
        {
            if (plans.Count == 0) return;
            if (!Session.Dialogs.Confirm("Delete QA plans", $"Delete from Eclipse?", "Delete", danger: true,
                    rows: plans.Select(p => new Infrastructure.DialogRow(p.PlanId, p.CourseId)).ToList()))
                return;
            Infrastructure.Log.Info("Deleting QA plans: " + string.Join(", ", plans.Select(p => $"{p.CourseId}/{p.PlanId}")));
            await Shell.RunAsync("Deleting QA plans", async (pr, ct) =>
            {
                foreach (var g in plans.GroupBy(p => p.CourseId))
                {
                    pr.BeginStep($"Deleting {g.Count()} plan(s) from course {g.Key}");
                    await Session.Service.DeleteQaPlansAsync(g.Key, g.Select(p => p.PlanId).ToList(), pr.Reporter, ct);
                    foreach (var p in g) Session.QaPlans.Remove(p);
                }
            });
            SelectedQaPlan = QaPlans.FirstOrDefault();
            NotifyFooter();
            if (QaPlans.Count == 0) Shell.Navigate(Shell.Planning);
        }

        [RelayCommand]
        private void AddNew()
        {
            var covered = new HashSet<string>(QaPlans.SelectMany(p => p.AssignedRows.Select(r => r.Id)));
            Shell.Planning.PrepareForNewPlans(covered);
            Shell.Navigate(Shell.Ptvs);
        }
    }
}
