using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SrsMcPsqa.App.Infrastructure;
using SrsMcPsqa.Core.Services;
using Wpf.Ui.Controls;

namespace SrsMcPsqa.App.ViewModels
{
    /// <summary>Screen 1: open the patient, choose the clinical plan and the QA course.</summary>
    public sealed partial class PatientPlanViewModel : PageViewModel
    {
        public PatientPlanViewModel(ShellViewModel shell) : base(shell, "Patient & plan", SymbolRegular.Person24, 1)
        {
            _patientId = shell.Session.Launch.PatientId;
            if (string.IsNullOrEmpty(_patientId) && shell.IsFake) _patientId = "FAKE001";
            // A new QA course created with the first QA plan: list it as an existing course from then on.
            shell.Session.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(PlanningSession.QaCourse) || Session.QaCourse is not CourseSummary c || c.WillBeCreated) return;
                if (QaCourses.Any(x => !x.WillBeCreated && string.Equals(x.Id, c.Id, StringComparison.OrdinalIgnoreCase))) return;
                QaCourses.Insert(QaCourses.Count - 1, c);
                _selectingCourse = true;
                SelectedQaCourse = c;
                _selectingCourse = false;
                NewQaCourseId = NextFreeCourseId(NewQaCourseId);
            };
        }

        [ObservableProperty] private string _patientId;
        [ObservableProperty] private string _patientText = "No patient open.";
        [ObservableProperty] private string? _modifyError;
        [ObservableProperty] private CourseSummary? _selectedCourse;
        [ObservableProperty] private PlanSummary? _selectedPlan;
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNewQaCourse))] private CourseSummary? _selectedQaCourse;
        /// <summary>ID for a new QA course (editable; default from Settings, made unique).</summary>
        [ObservableProperty] private string _newQaCourseId = "";
        [ObservableProperty] private string? _newQaCourseError;
        private readonly CourseSummary _newCourse = new CourseSummary { WillBeCreated = true };
        private bool _selectingCourse;
        public bool IsNewQaCourse => SelectedQaCourse?.WillBeCreated == true;
        /// <summary>Find existing QA plans: needs a selected plan (it's loaded first if needed).</summary>
        public bool CanFindExisting => SelectedPlan != null;

        public ObservableCollection<CourseSummary> Courses { get; } = new ObservableCollection<CourseSummary>();
        public ObservableCollection<PlanSummary> Plans { get; } = new ObservableCollection<PlanSummary>();
        public ObservableCollection<CourseSummary> QaCourses { get; } = new ObservableCollection<CourseSummary>();
        public ObservableCollection<ValidationMessage> Validation { get; } = new ObservableCollection<ValidationMessage>();


        public string PhantomStatus => Session.Settings.HasTemplate
            ? $"Template phantom: patient '{Session.Settings.TemplatePatientId}', images '{Session.Settings.Template0ImageId}' (0°) and '{Session.Settings.Template270ImageId}' (270°)."
            : "Template phantom images are not configured for this installation. Set them in Settings before creating QA plans.";

        public bool PhantomConfigured => Session.Settings.HasTemplate;

        private bool _autoOpened;

        public override void OnNavigatedTo()
        {
            OnPropertyChanged(nameof(PhantomStatus));
            OnPropertyChanged(nameof(PhantomConfigured));
            if (!_autoOpened && !string.IsNullOrWhiteSpace(PatientId))
            {
                _autoOpened = true;
                _ = OpenPatientAsync();
            }
        }

        [RelayCommand]
        private async Task OpenPatientAsync()
        {
            if (string.IsNullOrWhiteSpace(PatientId)) return;
            ModifyError = null;
            await Shell.RunAsync($"Opening patient {PatientId.Trim()}", async (p, ct) =>
            {
                p.BeginStep("Opening patient...");
                var patient = await Session.Service.OpenPatientAsync(PatientId.Trim(), ct);
                Session.Patient = patient;
                PatientText = $"{patient.Id} · {patient.DisplayName}";
                if (!patient.CanModify)
                {
                    ModifyError = "Read-only: the app isn't approved, or the patient is locked in Eclipse. Creating QA plans is off.";
                    Infrastructure.Log.Info("Read-only: " + patient.ModifyError);
                }
                FillCourses(patient);
            });
        }

        private void FillCourses(PatientSummary patient)
        {
            Courses.Clear(); QaCourses.Clear(); Plans.Clear();
            foreach (var c in patient.Courses) Courses.Add(c);
            foreach (var c in patient.Courses.Where(c => !c.IsCompleted)) QaCourses.Add(c);
            var launch = Session.Launch;
            SelectedCourse = Courses.FirstOrDefault(c => c.Id == launch.CourseId)
                             ?? Courses.FirstOrDefault(c => c.Plans.Any(p => !p.IsQaPlan));
            if (SelectedPlan == null) SelectedPlan = Plans.FirstOrDefault(p => p.PlanId == launch.PlanId) ?? Plans.FirstOrDefault();
            // Open courses, then "New course" (always offered; its ID defaults to the Settings QA course, made unique).
            string qaId = string.IsNullOrWhiteSpace(Session.Settings.QaCourseId) ? "PHYS_QA" : Session.Settings.QaCourseId.Trim();
            QaCourses.Add(_newCourse);
            NewQaCourseId = NextFreeCourseId(qaId);
            var configured = QaCourses.FirstOrDefault(c => !c.WillBeCreated && string.Equals(c.Id, qaId, StringComparison.OrdinalIgnoreCase));
            SelectedQaCourse = configured ?? _newCourse;
        }

        /// <summary>The ID, or ID_2, ID_3, … if a course of that ID exists (16 characters at most).</summary>
        private string NextFreeCourseId(string id)
        {
            id = string.IsNullOrWhiteSpace(id) ? "PHYS_QA" : id.Trim();
            bool Taken(string x) => Session.Patient?.Courses.Any(c => string.Equals(c.Id, x, StringComparison.OrdinalIgnoreCase)) == true
                                    || QaCourses.Any(c => !c.WillBeCreated && string.Equals(c.Id, x, StringComparison.OrdinalIgnoreCase));
            if (!Taken(id)) return id;
            string stem = System.Text.RegularExpressions.Regex.Replace(id, @"_\d+$", "");
            for (int n = 2; n < 100; n++)
            {
                string suffix = "_" + n;
                string candidate = (stem.Length + suffix.Length > 16 ? stem.Substring(0, 16 - suffix.Length) : stem) + suffix;
                if (!Taken(candidate)) return candidate;
            }
            return id;
        }

        partial void OnNewQaCourseIdChanged(string value) => ApplyQaCourse();

        /// <summary>Session QA course: the chosen course, or the new one when its ID is valid (otherwise none, with the reason).</summary>
        private void ApplyQaCourse()
        {
            NewQaCourseError = null;
            if (SelectedQaCourse?.WillBeCreated != true) { Session.QaCourse = SelectedQaCourse; return; }
            string id = (NewQaCourseId ?? "").Trim();
            if (id.Length == 0) NewQaCourseError = "Enter a course ID.";
            else if (id.Length > 16) NewQaCourseError = "16 characters at most.";
            else if (Session.Patient?.Courses.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)) == true
                     || QaCourses.Any(c => !c.WillBeCreated && string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
                NewQaCourseError = "A course with this ID exists. Choose it from the list.";
            _newCourse.Id = id;
            Session.QaCourse = NewQaCourseError == null ? _newCourse : null;
        }

        partial void OnSelectedCourseChanged(CourseSummary? value)
        {
            Plans.Clear();
            if (value == null) return;
            foreach (var p in value.Plans.Where(p => !p.IsQaPlan)) Plans.Add(p);
            SelectedPlan = Plans.FirstOrDefault(p => p.PlanId == Session.Launch.PlanId) ?? Plans.FirstOrDefault();
        }

        partial void OnSelectedPlanChanged(PlanSummary? value) => OnPropertyChanged(nameof(CanFindExisting));

        partial void OnSelectedQaCourseChanged(CourseSummary? value) { if (!_selectingCourse) ApplyQaCourse(); }

        [RelayCommand]
        private async Task LoadPlanAsync()
        {
            if (await LoadSelectedPlanAsync()) Shell.Navigate(Shell.Ptvs);
        }

        /// <summary>The selected plan is the one loaded.</summary>
        private bool SelectedPlanIsLoaded => Session.ClinicalPlan is ClinicalPlanData d && SelectedCourse != null && SelectedPlan != null
                                             && d.CourseId == SelectedCourse.Id && d.PlanId == SelectedPlan.PlanId;

        /// <summary>Reads the selected plan, its PTVs and dose; false if it can't be used.</summary>
        private async Task<bool> LoadSelectedPlanAsync()
        {
            if (SelectedCourse == null || SelectedPlan == null) return false;
            Validation.Clear();
            bool ok = await Shell.RunAsync($"Loading plan {SelectedPlan.PlanId}", async (p, ct) =>
            {
                p.BeginStep("Reading plan, PTVs and dose...");
                var data = await Session.Service.LoadClinicalPlanAsync(SelectedCourse.Id, SelectedPlan.PlanId, p.Reporter, ct);
                foreach (var v in data.Validation) Validation.Add(v);
                if (data.Validation.Any(v => v.Severity == ValidationSeverity.Error))
                    throw new System.InvalidOperationException("The plan can't be used for PSQA: " +
                        string.Join(" ", data.Validation.Where(v => v.Severity == ValidationSeverity.Error).Select(v => v.Text)));
                Session.SetClinicalPlan(data);
                if (Session.CalculationModelBlockedReason is string why)
                    Validation.Add(new ValidationMessage(ValidationSeverity.Warning, why));
                else if (CalculationModelCheck.IsUnknown(data.CalculationModel) && !string.IsNullOrWhiteSpace(Session.Settings.TemplateCalculationModel))
                    Validation.Add(new ValidationMessage(ValidationSeverity.Info,
                        "Calculation model not reported; checked on the first QA plan."));
            });
            if (!ok) return false;
            if (Session.CalculationModelBlockedReason is string reason)
            {
                Log.Warn("Calculation model check: " + reason);
                Session.Dialogs.ShowInfo("QA plans can't be created", reason);
            }
            return true;
        }

        /// <summary>Finds QA plans made earlier for the selected plan (loading it first if needed) and shows them in Review.</summary>
        [RelayCommand]
        private async Task FindExistingQaPlansAsync()
        {
            if (!SelectedPlanIsLoaded && !await LoadSelectedPlanAsync()) return;
            if (await Shell.Review.FindExistingAsync() > 0 || Session.QaPlans.Count > 0) Shell.Navigate(Shell.Review);
        }

        [RelayCommand]
        private void OpenSettings() => Shell.Navigate(Shell.Settings);
    }
}
