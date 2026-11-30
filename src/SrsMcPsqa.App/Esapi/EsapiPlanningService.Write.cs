using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SrsMcPsqa.Core.Services;
using VMS.TPS.Common.Model.API;
using VMS.TPS.Common.Model.Types;
using EsapiApplication = VMS.TPS.Common.Model.API.Application;
// Core DTOs aliased explicitly: ESAPI has types with the same names.
using PhantomImageInfo = SrsMcPsqa.Core.Services.PhantomImageInfo;
using QaPlanRequest = SrsMcPsqa.Core.Services.QaPlanRequest;
using QaPlanResult = SrsMcPsqa.Core.Services.QaPlanResult;
using TemplatePhantomSettings = SrsMcPsqa.Core.Services.TemplatePhantomSettings;
using ArrayOrientation = SrsMcPsqa.Core.Geometry.ArrayOrientation;
using Vec3 = SrsMcPsqa.Core.Geometry.Vec3;
using Box3 = SrsMcPsqa.Core.Geometry.Box3;
using QaPlanTag = SrsMcPsqa.Core.Models.QaPlanTag;
using QaPlanNaming = SrsMcPsqa.Core.Models.QaPlanNaming;
using QaPlanRequests = SrsMcPsqa.Core.Models.QaPlanRequests;
using ReferenceField = SrsMcPsqa.Core.Models.ReferenceField;

namespace SrsMcPsqa.Esapi
{
    /// <summary>
    /// Phase 4 write path, following what the Phase 0 spike verified on Citrix (ESAPI 18.1):
    /// <list type="bullet">
    /// <item>Phantom images: <c>CopyImageFromOtherPatient</c> (new study; BODY and its HU come across), reused when present.</item>
    /// <item>QA plan: <c>AddExternalPlanSetupAsVerificationPlan</c> (empty, linked, inherits the calculation model),
    /// prescription 1 fraction × clinical dose/fraction, ID from the naming pattern, app tag in the Comment.</item>
    /// <item>Beams copied in the clinical treatment order at the QA isocentre (<see cref="EsapiBeamCopier"/>).</item>
    /// <item>MUs: preset MUs passed to <c>CalculateDoseWithPresetValues</c> are ignored on verification plans, so beam
    /// weights are set to clinical MU ÷ (dose/fraction × 100 MU/Gy); every beam's MU is checked after calculation,
    /// corrected once if needed, otherwise the operation fails.</item>
    /// <item>Isocentre moves: <c>BeamParameters.Isocenter</c> + <c>ApplyParameters</c>, then recalculation with the same MU check.</item>
    /// </list>
    /// </summary>
    public sealed partial class EsapiPlanningService
    {
        /// <summary>Largest MU difference per beam accepted after calculation.</summary>
        public const double MuTolerance = 0.05;

        /// <summary>Save to Eclipse after every completed write (default). When false, <see cref="SaveAsync"/> must be called.</summary>
        public bool AutoSave { get; set; } = true;

        /// <summary>
        /// Calculation model the template phantom is set up for (department setting). QA plans are only created or
        /// recalculated when the clinical plan (and the QA plan) use it; "" refuses every calculation.
        /// </summary>
        public string RequiredCalculationModel { get; set; } = "";

        private readonly Dictionary<string, string> _studyCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ------------------------------------------------------------------ helpers
        private void RequireModifiable()
        {
            RequirePatient();
            if (!_canModify)
                throw new InvalidOperationException("Eclipse doesn't allow changes to this patient: " + (_modifyError ?? "unknown reason") + ". Close it in Eclipse if needed and re-open it here.");
        }

        /// <summary>
        /// Refuses (with the reason) unless the plan is calculated with the template phantom's model. A clinical plan whose
        /// model Eclipse doesn't report passes here; each QA plan's inherited model is checked (<paramref name="isQaPlan"/>).
        /// </summary>
        private void RequirePhantomModel(PlanSetup plan, string what, bool isQaPlan = false)
        {
            string model = SafeModel(plan);
            string? why = isQaPlan ? CalculationModelCheck.QaPlanBlockedReason(RequiredCalculationModel, model, plan.Id)
                                   : CalculationModelCheck.BlockedReason(RequiredCalculationModel, model);
            if (!isQaPlan && why == null && CalculationModelCheck.IsUnknown(model))
                _log($"{what}: Eclipse doesn't report its calculation model; the QA plans' inherited model is checked instead.");
            if (why != null)
            {
                _log($"Refused for {what} (model '{model}', template phantom model '{RequiredCalculationModel}'): {why}");
                throw new InvalidOperationException(why);
            }
        }

        private ExternalPlanSetup RequireClinicalPlan()
        {
            if (_clinicalCourseId == null || _clinicalPlanId == null) throw new InvalidOperationException("No clinical plan loaded.");
            return RequirePatient().Courses.FirstOrDefault(c => c.Id == _clinicalCourseId)?.ExternalPlanSetups.FirstOrDefault(p => p.Id == _clinicalPlanId)
                   ?? throw new InvalidOperationException($"Clinical plan '{_clinicalCourseId}/{_clinicalPlanId}' not found.");
        }

        public Task<CourseSummary> EnsureCourseAsync(string courseId, CancellationToken ct = default) =>
            _worker.RunAsync($"prepare course '{courseId}'", app =>
            {
                RequireModifiable();
                if (string.IsNullOrWhiteSpace(courseId)) throw new InvalidOperationException("No QA course ID is set (Settings).");
                if (courseId.Length > 16) throw new InvalidOperationException($"Course ID '{courseId}' is longer than 16 characters.");
                var patient = RequirePatient();
                var existing = patient.Courses.FirstOrDefault(c => string.Equals(c.Id, courseId, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    if (existing.IsCompleted()) throw new InvalidOperationException($"Course '{existing.Id}' exists but is completed; choose another QA course.");
                    return new CourseSummary { Id = existing.Id };
                }
                if (!patient.CanAddCourse()) throw new InvalidOperationException("Eclipse doesn't allow adding a course to this patient.");
                var course = patient.AddCourse();
                course.Id = courseId;
                _log($"Created course '{courseId}'.");
                SaveIfAuto(app, $"creating course '{courseId}'");
                return new CourseSummary { Id = course.Id };
            });

        public Task<IReadOnlyList<ExistingQaPlan>> FindExistingQaPlansAsync(IProgress<string>? progress = null, CancellationToken ct = default) =>
            _worker.RunAsync<IReadOnlyList<ExistingQaPlan>>("find existing QA plans", app =>
            {
                var clinical = RequireClinicalPlan();
                var clinicalMu = clinical.Beams.Where(b => !b.IsSetupField).ToDictionary(b => b.Id, b => b.Meterset.Value);
                var found = new List<ExistingQaPlan>();
                foreach (var course in RequirePatient().Courses)
                {
                    foreach (var qa in course.ExternalPlanSetups.ToList())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!QaPlanTag.TryParse(qa.Comment, out var tag) || tag!.SourcePlanUid != clinical.UID) continue;
                        progress?.Report($"Reading {course.Id}/{qa.Id}...");
                        var notes = new List<string>();
                        var beams = qa.Beams.Where(b => !b.IsSetupField).ToList();
                        var iso = beams.FirstOrDefault()?.IsocenterPosition.ToVec3() ?? default;
                        var ss = qa.StructureSet;
                        if (ss?.Image == null)
                        {
                            // Can't be listed without a phantom image; say so (the note used to be discarded).
                            progress?.Report($"{course.Id}/{qa.Id} has no phantom image; it can't be shown and is skipped.");
                            _log($"Skipped QA plan {course.Id}/{qa.Id}: no phantom image.");
                            continue;
                        }
                        var phantom = Info(tag.Orientation, ss, copied: false);

                        bool matches;
                        if (tag.IsReferenceField)
                        {
                            // 5×5 plan: one 100 MU field per clinical energy, at the clinical dose rate.
                            var specs = ReferenceFieldSpecs(clinical);
                            matches = beams.Count == specs.Count;
                            if (beams.Count != specs.Count) notes.Add($"{beams.Count} fields; the clinical plan has {specs.Count} energ{(specs.Count == 1 ? "y" : "ies")}.");
                            foreach (var f in specs)
                            {
                                var b = beams.FirstOrDefault(x => x.EnergyModeDisplayName == f.EnergyDisplay);
                                if (b == null) { matches = false; notes.Add($"No 5×5 field for {f.EnergyDisplay}."); continue; }
                                if (b.DoseRate != f.DoseRate) { matches = false; notes.Add($"{b.Id}: dose rate {b.DoseRate}, clinical {f.DoseRate}."); }
                                double q = b.Meterset.Value;
                                if (double.IsNaN(q) || Math.Abs(q - ReferenceField.MonitorUnits) > MuTolerance) { matches = false; notes.Add($"{b.Id}: {q:0.00} MU, should be {ReferenceField.MonitorUnits:0}."); }
                            }
                        }
                        else
                        {
                            // Beams and MUs against the clinical plan (re-optimised clinical plan → out of date).
                            matches = beams.Count == clinicalMu.Count;
                            foreach (var b in beams)
                            {
                                if (!clinicalMu.TryGetValue(b.Id, out var mu)) { matches = false; notes.Add($"Beam {b.Id} isn't in the clinical plan."); continue; }
                                double q = b.Meterset.Value;
                                if (double.IsNaN(q) || Math.Abs(q - mu) > MuTolerance) { matches = false; notes.Add($"Beam {b.Id}: {q:0.00} MU, clinical {mu:0.00} MU."); }
                            }
                            if (beams.Count != clinicalMu.Count) notes.Add($"{beams.Count} beams; the clinical plan has {clinicalMu.Count}.");
                        }

                        Core.Geometry.DoseGrid? dose = null;
                        if (qa.Dose != null && qa.IsDoseValid)
                            dose = ExtractQaDose(qa, QaPlanRequests.DoseRegion(tag.Orientation, phantom.UserOrigin), progress, ct);
                        else notes.Add("The plan has no valid calculated dose.");

                        found.Add(new ExistingQaPlan
                        {
                            Result = new QaPlanResult
                            {
                                CourseId = course.Id, PlanId = qa.Id, Orientation = tag.Orientation, Isocentre = iso,
                                CalculationSucceeded = dose != null, Dose = dose, Messages = notes.ToList(), IsReferenceField = tag.IsReferenceField,
                            },
                            Phantom = phantom, AssignedPtvIds = tag.PtvIds, InCompletedCourse = course.IsCompleted(),
                            MatchesClinicalPlan = matches, Notes = notes,
                        });
                        _log($"Found {(tag.IsReferenceField ? "5×5 constancy plan" : "QA plan")} {course.Id}/{qa.Id} ({tag.Orientation}); matches clinical: {matches}; dose: {dose != null}.");
                    }
                }
                return found;
            });

        private Course RequireCourse(string courseId)
        {
            var c = RequirePatient().Courses.FirstOrDefault(x => x.Id == courseId) ?? throw new InvalidOperationException($"Course '{courseId}' not found.");
            if (c.IsCompleted()) throw new InvalidOperationException($"Course '{courseId}' is completed; choose an open course for the QA plans.");
            return c;
        }

        /// <summary>A QA plan this app created for the loaded clinical plan; refuses untagged plans and other plans' QA plans.</summary>
        private static ExternalPlanSetup RequireTaggedPlan(Course course, string planId, string clinicalUid)
        {
            var plan = course.ExternalPlanSetups.FirstOrDefault(p => string.Equals(p.Id, planId, StringComparison.OrdinalIgnoreCase))
                       ?? throw new InvalidOperationException($"Plan '{planId}' not found in course '{course.Id}'.");
            CheckTag(plan, planId, clinicalUid, "it is left untouched");
            return plan;
        }

        /// <summary>
        /// The plan carries this app's tag for <paramref name="clinicalUid"/>. A QA plan of another clinical plan must not be
        /// recalculated with this plan's MUs or deleted from this plan's session.
        /// </summary>
        private static void CheckTag(PlanSetup plan, string planId, string clinicalUid, string consequence)
        {
            if (!QaPlanTag.TryParse(plan.Comment, out var tag))
                throw new InvalidOperationException($"Plan '{planId}' was not created by this app (no tag in its Comment); {consequence}.");
            if (tag!.SourcePlanUid != clinicalUid)
                throw new InvalidOperationException($"Plan '{planId}' is a QA plan for a different clinical plan; {consequence}.");
        }

        private void SaveIfAuto(EsapiApplication app, string what)
        {
            if (!AutoSave) { _log($"Not saving after {what} (auto-save off)."); return; }
            app.SaveModifications();
            _log($"Saved after {what}.");
        }

        /// <summary>Save pending changes to Eclipse (used when auto-save is off).</summary>
        public Task SaveAsync() => _worker.RunAsync("save changes", app =>
        {
            if (_patient != null && _canModify) app.SaveModifications();
            return true;
        });

        private static double ToGy(DoseValue dv) => EsapiExtraction.ToGy(dv, null);

        // ------------------------------------------------------------------ phantom images
        public Task<IReadOnlyList<PhantomImageInfo>> EnsurePhantomImagesAsync(TemplatePhantomSettings settings, IReadOnlyCollection<ArrayOrientation> orientations,
            IProgress<string>? progress = null, CancellationToken ct = default, IProgress<QaProgressEvent>? steps = null) =>
            _worker.RunAsync<IReadOnlyList<PhantomImageInfo>>("prepare the phantom images", app =>
            {
                RequireModifiable();
                if (string.IsNullOrWhiteSpace(settings.PatientId)) throw new InvalidOperationException("The template phantom patient is not set (Settings).");
                var result = new List<PhantomImageInfo>();
                var toCopy = new List<ArrayOrientation>();

                foreach (var o in orientations.Distinct())
                {
                    var existing = FindPhantomInPatient(settings.ImageId(o));
                    if (existing != null)
                    {
                        progress?.Report($"Phantom image '{existing.Image.Id}' is already in the patient; reusing it.");
                        steps?.Report(new QaProgressEvent { PlanId = QaSteps.PhantomImages, Step = $"Reuse {existing.Image.Id}", State = QaStepState.Done, Detail = "already in the patient" });
                        result.Add(Info(o, existing, copied: false));
                    }
                    else toCopy.Add(o);
                }
                if (toCopy.Count == 0) return result;

                // Studies left empty in Settings are looked up in the template patient (one patient open at a time).
                var studies = QaSteps.Run(steps, QaSteps.PhantomImages, "Find template studies", () => ResolveTemplateStudies(app, settings, toCopy, progress));
                foreach (var o in toCopy)
                {
                    ct.ThrowIfCancellationRequested();
                    string imageId = settings.ImageId(o);
                    progress?.Report($"Copying phantom image '{imageId}' from '{settings.PatientId}' (study '{studies[o]}')...");
                    var sw = Stopwatch.StartNew();
                    var ss = QaSteps.Run(steps, QaSteps.PhantomImages, $"Copy {imageId}", () =>
                    {
                        var copied = RequirePatient().CopyImageFromOtherPatient(settings.PatientId, studies[o], imageId)
                                     ?? throw new InvalidOperationException($"Copying image '{imageId}' returned no structure set.");
                        if (!HasBody(copied))
                            throw new InvalidOperationException($"The copied image '{imageId}' has no BODY/EXTERNAL structure, so it can't be calculated. Check the template patient.");
                        return copied;
                    }, _ => $"from {settings.PatientId}, study {studies[o]}");
                    _log($"Copied phantom image '{imageId}' in {sw.Elapsed.TotalSeconds:F1} s (structure set {ss.Id}, UID {ss.UID}).");
                    result.Add(Info(o, ss, copied: true));
                    QaSteps.Run(steps, QaSteps.PhantomImages, "Save", () => SaveIfAuto(app, $"copying '{imageId}'"));
                }
                return result;
            });

        private static PhantomImageInfo Info(ArrayOrientation o, StructureSet ss, bool copied) => new PhantomImageInfo
        {
            Orientation = o, ImageId = ss.Image.Id, StructureSetId = ss.Id, StructureSetUid = ss.UID,
            UserOrigin = ss.Image.UserOrigin.ToVec3(), WasCopied = copied,
        };

        private static bool HasBody(StructureSet ss) =>
            ss.Structures.Any(s => !s.IsEmpty && (s.DicomType == "EXTERNAL" || s.DicomType == "BODY"));

        /// <summary>A phantom image already in the patient: same image ID, with a structure set that has a BODY.</summary>
        private StructureSet? FindPhantomInPatient(string imageId) =>
            RequirePatient().StructureSets.Where(s => s.Image != null && s.Image.Id == imageId && HasBody(s)).LastOrDefault();

        private Dictionary<ArrayOrientation, string> ResolveTemplateStudies(EsapiApplication app, TemplatePhantomSettings settings,
            IReadOnlyCollection<ArrayOrientation> orientations, IProgress<string>? progress)
        {
            var result = new Dictionary<ArrayOrientation, string>();
            var missing = new List<ArrayOrientation>();
            foreach (var o in orientations)
            {
                string key = settings.PatientId + "|" + settings.ImageId(o);
                if (!string.IsNullOrWhiteSpace(settings.StudyId(o))) result[o] = settings.StudyId(o);
                else if (_studyCache.TryGetValue(key, out var cached)) result[o] = cached;
                else missing.Add(o);
            }
            if (missing.Count == 0) return result;

            progress?.Report($"Looking up the template images in '{settings.PatientId}'...");
            string current = _patientId ?? throw new InvalidOperationException("No patient is open.");
            app.SaveModifications(); // closing the patient would discard unsaved changes
            app.ClosePatient();
            _patient = null;
            try
            {
                var tp = app.OpenPatientById(settings.PatientId) ?? throw new InvalidOperationException($"Template patient '{settings.PatientId}' not found.");
                foreach (var o in missing)
                {
                    var (study, img, error) = EsapiExtraction.FindTemplateImage(tp, null, settings.ImageId(o));
                    if (img == null) throw new InvalidOperationException($"Template {(o == ArrayOrientation.Deg0 ? "0°" : "270°")} image: {error}");
                    result[o] = study!.Id;
                    _studyCache[settings.PatientId + "|" + settings.ImageId(o)] = study.Id;
                }
            }
            catch (Exception lookupEx)
            {
                // Re-open the patient, but report why the lookup failed: a re-open failure in a finally block used to
                // replace that reason.
                try
                {
                    app.ClosePatient();
                    Open(app, current);
                }
                catch (Exception reopenEx)
                {
                    throw new InvalidOperationException($"{lookupEx.Message} Re-opening patient '{current}' afterwards also failed: {reopenEx.Message}", lookupEx);
                }
                throw;
            }
            app.ClosePatient();
            Open(app, current);
            if (!_canModify) throw new InvalidOperationException("Re-opening the patient after reading the template failed to allow changes: " + _modifyError);
            return result;
        }

        // ------------------------------------------------------------------ create
        public Task<QaPlanResult> CreateQaPlanAsync(QaPlanRequest request, IProgress<string>? progress = null, CancellationToken ct = default,
            IProgress<QaProgressEvent>? steps = null) =>
            _worker.RunAsync($"create QA plan '{request.PlanId}'", app =>
            {
                RequireModifiable();
                var clinical = RequireClinicalPlan();
                RequirePhantomModel(clinical, "the clinical plan");
                var course = RequireCourse(request.QaCourseId);
                if (request.PlanId.Length > QaPlanNaming.MaxIdLength)
                    throw new InvalidOperationException($"Plan ID '{request.PlanId}' is longer than {QaPlanNaming.MaxIdLength} characters.");
                if (course.PlanSetups.Any(p => string.Equals(p.Id, request.PlanId, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"Plan ID '{request.PlanId}' already exists in course '{course.Id}'.");
                var ss = RequirePatient().StructureSets.FirstOrDefault(s => s.UID == request.StructureSetUid)
                         ?? throw new InvalidOperationException("The phantom structure set was not found in the patient.");

                // QA plans are verification plans of the clinical plan; the 5×5 constancy plan verifies nothing (ordinary plan).
                bool ordinary = request.IsReferenceField;
                progress?.Report($"{request.PlanId}: creating the {(ordinary ? "plan" : "verification plan")} on '{ss.Image.Id}'...");
                var qa = ordinary
                    ? QaSteps.Run(steps, request.PlanId, "Create plan", () => course.AddExternalPlanSetup(ss), _ => $"on {ss.Image.Id}")
                    : QaSteps.Run(steps, request.PlanId, "Create verification plan", () => course.AddExternalPlanSetupAsVerificationPlan(ss, clinical),
                        _ => $"on {ss.Image.Id}, verifies {clinical.Id}");
                try
                {
                    return request.IsReferenceField
                        ? BuildReferencePlan(app, clinical, course, qa, request, progress, ct, steps)
                        : BuildQaPlan(app, clinical, course, qa, request, progress, ct, steps);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    // Don't leave a half-made plan behind that the app doesn't list.
                    string note;
                    try
                    {
                        course.RemovePlanSetup(qa);
                        SaveIfAuto(app, $"removing the incomplete '{request.PlanId}'");
                        note = $"The incomplete plan '{request.PlanId}' was removed.";
                    }
                    catch (Exception removeEx)
                    {
                        note = $"The incomplete plan '{request.PlanId}' could not be removed ({removeEx.Message}); delete it in Eclipse.";
                    }
                    throw new InvalidOperationException($"{ex.Message} {note}", ex);
                }
            });

        private QaPlanResult BuildQaPlan(EsapiApplication app, ExternalPlanSetup clinical, Course course, ExternalPlanSetup qa, QaPlanRequest request,
            IProgress<string>? progress, CancellationToken ct, IProgress<QaProgressEvent>? steps)
        {
                // Once the plan exists, finish it (calculate, read, save): Cancel takes effect between plans, so it
                // never leaves an uncalculated or unsaved plan behind.
                ct = CancellationToken.None;
                var messages = new List<string>();
                QaSteps.Run(steps, request.PlanId, "Set ID, prescription and calculation model", () =>
                {
                    qa.Id = request.PlanId;
                    qa.Comment = new QaPlanTag(clinical.UID, request.Orientation, request.AssignedPtvIds).Format();
                    // PSQA: one fraction at the clinical dose per fraction (the clinical MUs are per fraction).
                    qa.SetPrescription(1, clinical.DosePerFraction, clinical.TreatmentPercentage);
                    messages.Add($"Prescription 1 × {clinical.DosePerFraction}.");
                    // A verification plan inherits the clinical model (checked here); an ordinary plan gets the phantom's model.
                    messages.AddRange(qa.VerifiedPlan == null ? SetReferenceModel(clinical, qa) : MatchCalculationModel(clinical, qa));
                    RequirePhantomModel(qa, $"QA plan '{request.PlanId}'", isQaPlan: true);
                    return qa.GetCalculationModel(CalculationType.PhotonVolumeDose);
                }, model => $"1 × {clinical.DosePerFraction}, {model}");

                progress?.Report($"{request.PlanId}: copying beams at isocentre {request.Isocentre}...");
                var iso = new VVector(request.Isocentre.X, request.Isocentre.Y, request.Isocentre.Z);
                QaSteps.Run(steps, request.PlanId, "Copy beams", () =>
                {
                    EsapiBeamCopier.CopyAll(clinical, qa, iso, m => { _log(m); progress?.Report($"{request.PlanId}: {m}"); });
                    return qa.Beams.Count(b => !b.IsSetupField);
                }, n => $"{n} beams, clinical order");
                QaSteps.Run(steps, request.PlanId, "Save", () => SaveIfAuto(app, $"creating '{request.PlanId}'"));

                messages.AddRange(CalculateWithClinicalMus(clinical, qa, request.PlanId, progress, ct, steps));
                var dose = QaSteps.Run(steps, request.PlanId, "Read calculated dose", () => ExtractQaDose(qa, request.DoseRegion, progress, ct));
                QaSteps.Run(steps, request.PlanId, "Save", () => SaveIfAuto(app, $"calculating '{request.PlanId}'"));
                return new QaPlanResult
                {
                    CourseId = course.Id, PlanId = qa.Id, Orientation = request.Orientation, Isocentre = request.Isocentre,
                    CalculationSucceeded = true, Messages = messages, Dose = dose,
                };
        }

        /// <summary>
        /// The 5×5 constancy field plan on the phantom image: one 5 × 5 cm jaw field (MLC retracted, collimator 0°, couch 0°)
        /// per clinical energy at the clinical dose rate, gantry 0° (0° image) or 90° (270° image), isocentre at the MapCHECK
        /// user origin, 100 MU each. Same model and options as the clinical plan.
        /// </summary>
        private QaPlanResult BuildReferencePlan(EsapiApplication app, ExternalPlanSetup clinical, Course course, ExternalPlanSetup qa, QaPlanRequest request,
            IProgress<string>? progress, CancellationToken ct, IProgress<QaProgressEvent>? steps)
        {
            ct = CancellationToken.None; // finish the plan once it exists (see BuildQaPlan)
            var messages = new List<string>();
            QaSteps.Run(steps, request.PlanId, "Set ID, prescription and calculation model", () =>
            {
                qa.Id = request.PlanId;
                qa.Comment = new QaPlanTag(clinical.UID, request.Orientation, Array.Empty<string>(), isReferenceField: true).Format();
                // Same prescription as the QA plans: the MU method sets weights from the dose per fraction.
                qa.SetPrescription(1, clinical.DosePerFraction, clinical.TreatmentPercentage);
                messages.AddRange(SetReferenceModel(clinical, qa));
                RequirePhantomModel(qa, $"5×5 plan '{request.PlanId}'", isQaPlan: true);
                return qa.GetCalculationModel(CalculationType.PhotonVolumeDose);
            }, model => model);

            var fields = ReferenceFieldSpecs(clinical);
            double gantry = ReferenceField.GantryAngle(request.Orientation);
            var iso = new VVector(request.Isocentre.X, request.Isocentre.Y, request.Isocentre.Z);
            progress?.Report($"{request.PlanId}: adding {fields.Count} 5×5 field(s) at gantry {gantry:0}°...");
            QaSteps.Run(steps, request.PlanId, "Add 5×5 fields", () => AddReferenceFields(qa, clinical, gantry, iso),
                n => $"{n} × 5×5 cm, gantry {gantry:0}°: {string.Join(", ", fields.Select(f => $"{f.EnergyDisplay} {f.DoseRate} MU/min"))}");
            QaSteps.Run(steps, request.PlanId, "Save", () => SaveIfAuto(app, $"creating '{request.PlanId}'"));

            messages.AddRange(CalculateReferenceField(qa, request.PlanId, progress, ct, steps));
            var dose = QaSteps.Run(steps, request.PlanId, "Read calculated dose", () => ExtractQaDose(qa, request.DoseRegion, progress, ct));
            QaSteps.Run(steps, request.PlanId, "Save", () => SaveIfAuto(app, $"calculating '{request.PlanId}'"));
            return new QaPlanResult
            {
                CourseId = course.Id, PlanId = qa.Id, Orientation = request.Orientation, Isocentre = request.Isocentre,
                CalculationSucceeded = true, Messages = messages, Dose = dose, IsReferenceField = true,
            };
        }

        /// <summary>
        /// An ordinary plan (the 5×5, or a QA plan with fixed MUs) doesn't inherit the clinical model: set the template phantom's model (the
        /// clinical plan's model, which Eclipse may not report, is checked on the QA plans), else the clinical one, and copy
        /// the clinical calculation options this model also has (e.g. grid size).
        /// </summary>
        private IEnumerable<string> SetReferenceModel(ExternalPlanSetup clinical, ExternalPlanSetup qa)
        {
            var notes = new List<string>();
            string model = !string.IsNullOrWhiteSpace(RequiredCalculationModel) ? RequiredCalculationModel.Trim() : SafeModel(clinical);
            if (model.Length == 0) throw new InvalidOperationException($"No calculation model to use for '{qa.Id}' (set the template phantom's model in Settings).");
            if (qa.GetCalculationModel(CalculationType.PhotonVolumeDose) != model) qa.SetCalculationModel(CalculationType.PhotonVolumeDose, model);
            notes.Add($"Calculation model {model}.");
            var clinOpts = clinical.PhotonCalculationOptions ?? new Dictionary<string, string>();
            var qaOpts = qa.GetCalculationOptions(model) ?? new Dictionary<string, string>();
            foreach (var kv in clinOpts)
            {
                if (!qaOpts.TryGetValue(kv.Key, out var current) || current == kv.Value) continue;
                if (qa.SetCalculationOption(model, kv.Key, kv.Value)) notes.Add($"Option {kv.Key} = {kv.Value}.");
                else _log($"{qa.Id}: calculation option {kv.Key} = {kv.Value} not accepted; keeping {current}.");
            }
            return notes;
        }

        /// <summary>One 5×5 field per energy of the clinical treatment beams (machine and dose rate of the first beam of that energy).</summary>
        private static List<(string Machine, string Energy, string? Fluence, string EnergyDisplay, int DoseRate, string BeamId)> ReferenceFieldSpecs(ExternalPlanSetup clinical) =>
            clinical.Beams.Where(b => !b.IsSetupField).GroupBy(b => b.EnergyModeDisplayName).Select(g =>
            {
                var b = g.First();
                var (energy, fluence) = EsapiBeamCopier.SplitEnergyMode(b.EnergyModeDisplayName);
                return (b.TreatmentUnit.Id, energy, fluence, b.EnergyModeDisplayName, b.DoseRate, ReferenceField.BeamId(b.EnergyModeDisplayName));
            }).ToList();

        /// <summary>
        /// The verification plan inherits the clinical calculation model (seen on Citrix). If the clinical plan reports a
        /// model, make sure it's the same, and copy its options (incl. grid size) where they differ.
        /// </summary>
        private IEnumerable<string> MatchCalculationModel(ExternalPlanSetup clinical, ExternalPlanSetup qa)
        {
            var notes = new List<string>();
            string clinModel = clinical.GetCalculationModel(CalculationType.PhotonVolumeDose);
            if (string.IsNullOrEmpty(clinModel)) clinModel = clinical.PhotonCalculationModel ?? "";
            string qaModel = qa.GetCalculationModel(CalculationType.PhotonVolumeDose);
            if (clinModel.Length > 0 && clinModel != qaModel)
            {
                qa.SetCalculationModel(CalculationType.PhotonVolumeDose, clinModel);
                qaModel = clinModel;
            }
            notes.Add($"Calculation model {qaModel}.");
            if (qaModel.Length == 0) throw new InvalidOperationException("The QA plan has no photon calculation model.");

            var clinOpts = clinical.PhotonCalculationOptions ?? new Dictionary<string, string>();
            if (clinOpts.Count == 0 && clinModel.Length > 0) clinOpts = clinical.GetCalculationOptions(clinModel);
            var qaOpts = qa.GetCalculationOptions(qaModel);
            foreach (var kv in clinOpts)
            {
                qaOpts.TryGetValue(kv.Key, out var current);
                if (current == kv.Value) continue;
                if (!qa.SetCalculationOption(qaModel, kv.Key, kv.Value))
                    throw new InvalidOperationException($"Could not set calculation option {kv.Key} = {kv.Value} on the QA plan.");
                notes.Add($"Option {kv.Key} = {kv.Value}.");
            }
            return notes;
        }

        /// <summary>
        /// Intensity-modulated fields (VMAT, sliding window, step-and-shoot) get their MUs from the weights before the
        /// calculation; any other field (static, conformal or open arc) is calculated, then its weight is scaled to the
        /// target MU without recalculating (see <see cref="CalculateWithMus"/>).
        /// </summary>
        private static bool IsIntensityModulated(Beam b) =>
            b.MLCPlanType == MLCPlanType.VMAT || b.MLCPlanType == MLCPlanType.DoseDynamic
            || (b.MLCPlanType == MLCPlanType.Static && b.ControlPoints.Count() > 2);

        /// <summary>
        /// Calculate once so that every beam gets exactly its clinical MU (see <see cref="CalculateWithMus"/>).
        /// </summary>
        private IEnumerable<string> CalculateWithClinicalMus(ExternalPlanSetup clinical, ExternalPlanSetup qa, string planId, IProgress<string>? progress,
            CancellationToken ct, IProgress<QaProgressEvent>? steps)
        {
            var clinicalMu = clinical.Beams.Where(b => !b.IsSetupField).ToDictionary(b => b.Id, b => b.Meterset);
            var unknown = qa.Beams.Where(b => !b.IsSetupField && !clinicalMu.ContainsKey(b.Id)).Select(b => b.Id).ToList();
            if (unknown.Count > 0) throw new InvalidOperationException($"QA beams without a clinical beam of the same ID: {string.Join(", ", unknown)}.");
            return CalculateWithMus(qa, clinicalMu, "the clinical MUs", planId, progress, ct, steps);
        }

        /// <summary>The 5×5 constancy plan (an ordinary plan): every field 100 MU.</summary>
        private IEnumerable<string> CalculateReferenceField(ExternalPlanSetup qa, string planId, IProgress<string>? progress,
            CancellationToken ct, IProgress<QaProgressEvent>? steps)
        {
            var target = qa.Beams.Where(b => !b.IsSetupField)
                .ToDictionary(b => b.Id, b => new MetersetValue(ReferenceField.MonitorUnits, DosimeterUnit.MU));
            return CalculateWithMus(qa, target, $"{ReferenceField.MonitorUnits:0} MU per field", planId, progress, ct, steps);
        }

        /// <summary>One 5×5 cm STATIC jaw field per clinical energy (MLC retracted, collimator and couch 0°).</summary>
        private int AddReferenceFields(ExternalPlanSetup qa, ExternalPlanSetup clinical, double gantry, VVector iso)
        {
            double h = ReferenceField.FieldSizeMm / 2;
            var fields = ReferenceFieldSpecs(clinical);
            foreach (var f in fields)
            {
                var mp = new ExternalBeamMachineParameters(f.Machine, f.Energy, f.DoseRate, ReferenceField.Technique, f.Fluence);
                var b = qa.AddStaticBeam(mp, new VRect<double>(-h, -h, h, h), 0, gantry, 0, iso);
                b.Id = f.BeamId;
                _log($"{qa.Id}: field {f.BeamId}: {f.Machine} {f.EnergyDisplay}, {f.DoseRate} MU/min, technique {ReferenceField.Technique}, 5×5 cm jaws, gantry {gantry:0}°, couch 0°.");
            }
            return fields.Count;
        }

        /// <summary>
        /// One calculation, no recalculation; every beam must end at its target MU, else the plan fails (and is removed).
        /// <list type="bullet">
        /// <item>All fields intensity-modulated (VMAT etc.): weights = target MU ÷ (dose per fraction × 100 MU/Gy) before the
        /// calculation, which gives exactly the target MUs (V9: preset MUs are passed too but ignored on v18 verification plans).</item>
        /// <item>Otherwise (static, conformal/open arc, the 5×5): CalculateDose, then each field's weight × target ÷ calculated MU,
        /// without recalculating: for these fields Eclipse scales the field's dose and MU with its weight. This is how
        /// published ESAPI QA scripts set MUs for non-IMRT fields (x2sky/Esapi_CreateQAPlan, travisschultz/TPS_Validation).
        /// Recalculating after changing the weights is refused ("Fixed MU calculation is needed but not supported").</item>
        /// </list>
        /// </summary>
        private IEnumerable<string> CalculateWithMus(ExternalPlanSetup qa, IReadOnlyDictionary<string, MetersetValue> clinicalMu, string what,
            string planId, IProgress<string>? progress, CancellationToken ct, IProgress<QaProgressEvent>? steps)
        {
            var beams = qa.Beams.Where(b => !b.IsSetupField).ToList();
            if (beams.Count == 0) throw new InvalidOperationException($"'{planId}' has no fields to calculate.");
            var presets = beams.Select(b => new KeyValuePair<string, MetersetValue>(b.Id, clinicalMu[b.Id])).ToList();
            bool scaleAfter = !beams.All(IsIntensityModulated);

            double dpf = ToGy(qa.DosePerFraction);
            if (!(dpf > 0)) throw new InvalidOperationException("The QA plan has no dose per fraction, so its MUs can't be set.");
            if (!scaleAfter) foreach (var b in beams) SetWeight(b, clinicalMu[b.Id].Value / (dpf * 100.0));

            var notes = new List<string>();
            string model = qa.GetCalculationModel(CalculationType.PhotonVolumeDose);
            int controlPoints = beams.Sum(b => b.ControlPoints.Count());
            ct.ThrowIfCancellationRequested();
            string method = scaleAfter ? "weights scaled after the calculation" : "beam weights";
            progress?.Report($"{planId}: calculating dose with {what} ({method}); this can take several minutes and can't be interrupted...");
            const string stepName = "Calculate dose";
            string calcDetail = $"{model}, {beams.Count} beams, {controlPoints} control points, {method}";
            steps?.Report(new QaProgressEvent
            {
                PlanId = planId, Step = stepName, State = QaStepState.Running, IsCalculation = true,
                Model = model, Beams = beams.Count, ControlPoints = controlPoints, Detail = calcDetail,
            });
            var sw = Stopwatch.StartNew();
            CalculationResult res;
            var trace = new CalculationTrace(planId, stepName, steps, _log);
            try
            {
                using (EclipseTraceListener.Attach(trace.OnLine))
                    res = scaleAfter ? qa.CalculateDose() : qa.CalculateDoseWithPresetValues(presets);
            }
            catch (Exception ex)
            {
                steps?.Report(new QaProgressEvent { PlanId = planId, Step = stepName, State = QaStepState.Failed, IsCalculation = true, Duration = sw.Elapsed, Detail = ex.Message });
                throw;
            }
            finally { trace.LogSummary(); }
            var warnings = trace.Issues;
            steps?.Report(new QaProgressEvent
            {
                PlanId = planId, Step = stepName, State = res.Success ? QaStepState.Done : QaStepState.Failed, IsCalculation = true,
                Model = model, Beams = beams.Count, ControlPoints = controlPoints, Duration = sw.Elapsed,
                Detail = res.Success ? calcDetail : "Eclipse reported that the calculation failed",
                Warnings = warnings.Count > 0 ? warnings : null,
            });
            foreach (var w in warnings) { _log($"{planId}: {w}"); if (!notes.Contains(w)) notes.Add(w); }
            if (!res.Success) throw new InvalidOperationException($"Eclipse reported that the dose calculation of '{planId}' failed.");
            _log($"{planId}: calculated in {sw.Elapsed.TotalSeconds:F0} s ({model}, {beams.Count} beams, {controlPoints} CPs, {method}).");

            if (scaleAfter)
            {
                // No recalculation: Eclipse scales each field's dose and MU with its weight.
                var scaled = new List<string>();
                foreach (var b in beams)
                {
                    double mu = b.Meterset.Value, target = clinicalMu[b.Id].Value;
                    if (!(mu > 0)) throw new InvalidOperationException($"'{planId}': Eclipse gave field {b.Id} no MU, so its weight can't be scaled.");
                    double w = b.WeightFactor;
                    SetWeight(b, w * target / mu);
                    scaled.Add($"{b.Id} {mu:0.00} → {b.Meterset.Value:0.00} MU (weight {w:0.####} → {b.WeightFactor:0.####})");
                }
                _log($"{planId}: weights scaled to {what}: {string.Join("; ", scaled)}; dose valid: {qa.IsDoseValid}.");
                if (!qa.IsDoseValid)
                    throw new InvalidOperationException($"'{planId}': Eclipse marked the dose invalid after the field weights were scaled to {what}, " +
                        "so it would need a recalculation. The plan is removed.");
            }

            var diffs = beams.Select(b => (b.Id, qa: b.Meterset.Value, clin: clinicalMu[b.Id].Value)).ToList();
            double worst = diffs.Max(d => double.IsNaN(d.qa) ? double.PositiveInfinity : Math.Abs(d.qa - d.clin));
            bool ok = worst <= MuTolerance;
            steps?.Report(new QaProgressEvent
            {
                PlanId = planId, Step = "Check MUs", State = ok ? QaStepState.Done : QaStepState.Failed,
                Detail = ok ? $"equal to {what} (max difference {worst:0.000} MU)" : $"off by up to {worst:0.000} MU",
                MuResults = diffs.Select(d => new BeamMuResult(d.Id, d.qa, d.clin, MuTolerance)).ToList(),
            });
            if (!ok)
                throw new InvalidOperationException($"'{planId}': the calculated MUs aren't {what} ({method}): " +
                    string.Join(", ", diffs.Select(d => $"{d.Id} {d.qa:0.00} vs {d.clin:0.00}")) +
                    ". The plan isn't recalculated or corrected; it is removed. Send the log to whoever maintains the app.");
            notes.Add($"Calculated in {sw.Elapsed.TotalMinutes:0.0} min with {method}. MUs equal {what} (max difference {worst:0.000} MU): " +
                      string.Join(", ", diffs.Select(d => $"{d.Id} {d.qa:0.00}")) + ".");
            return notes;
        }

        /// <summary>
        /// Turns Eclipse's trace output during a calculation into progress events (throttled) and writes every line to
        /// the log, so the format can be checked (whether dose calculation reports progress this way is unconfirmed).
        /// </summary>
        private sealed class CalculationTrace
        {
            private readonly string _planId, _step;
            private readonly IProgress<QaProgressEvent>? _steps;
            private readonly Action<string> _log;
            private readonly object _lock = new object();
            private readonly List<CalculationIssue> _issues = new List<CalculationIssue>();
            private int _lines, _progressLines, _infoLines;
            private double _lastPercent = -1;
            private string? _lastMessage;
            private DateTime _lastReport = DateTime.MinValue;

            public CalculationTrace(string planId, string step, IProgress<QaProgressEvent>? steps, Action<string> log)
            {
                _planId = planId; _step = step; _steps = steps; _log = log;
            }

            /// <summary>Eclipse's warnings and errors for this calculation, one line per distinct message.</summary>
            public IReadOnlyList<string> Issues { get { lock (_lock) return EclipseTrace.Summarise(_issues); } }

            public void OnLine(string line)
            {
                if (EclipseTrace.IsNoise(line)) return;
                double? pct = EclipseTrace.ProgressPercent(line);
                var issue = pct.HasValue ? null : EclipseTrace.ParseIssue(line);
                // A "Progress N%" line is shown as the percentage, not repeated as a message.
                string? msg = pct.HasValue ? null : EclipseTrace.DisplayMessage(line);
                bool report;
                lock (_lock)
                {
                    _lines++;
                    if (issue != null) _issues.Add(issue);
                    // Log progress every 10 %, warnings/errors and other messages; count the per-beam "Information" lines only.
                    if (pct.HasValue) { _progressLines++; if (pct.Value % 10 == 0) _log($"Eclipse ({_planId}): {line.Trim()}"); }
                    else if (issue == null && msg == null) _infoLines++;
                    else if (issue == null) _log($"Eclipse ({_planId}): {line.Trim()}");

                    var now = DateTime.UtcNow;
                    bool percentMoved = pct.HasValue && Math.Abs(pct.Value - _lastPercent) >= 1;
                    bool messageChanged = msg != null && issue == null && msg != _lastMessage && (now - _lastReport).TotalSeconds >= 0.5;
                    report = percentMoved || messageChanged;
                    if (pct.HasValue) _lastPercent = pct.Value;
                    if (msg != null && issue == null) _lastMessage = msg;
                    if (report) _lastReport = now;
                }
                if (report)
                    _steps?.Report(new QaProgressEvent
                    {
                        PlanId = _planId, Step = _step, State = QaStepState.Running, IsCalculation = true,
                        EclipsePercent = pct, EclipseMessage = issue == null ? msg : null,
                    });
            }

            public void LogSummary()
            {
                lock (_lock)
                    _log(_lines == 0
                        ? $"{_planId}: Eclipse wrote no trace output during the calculation (progress was estimated)."
                        : $"{_planId}: Eclipse wrote {_lines} trace line(s): {_progressLines} progress, {_issues.Count} warning/error, {_infoLines} information (not logged).");
            }
        }

        private static void SetWeight(Beam b, double weight)
        {
            var ep = b.GetEditableParameters();
            ep.WeightFactor = weight;
            b.ApplyParameters(ep);
        }

        private Core.Geometry.DoseGrid ExtractQaDose(ExternalPlanSetup qa, Box3 region, IProgress<string>? progress, CancellationToken ct)
        {
            try { qa.DoseValuePresentation = DoseValuePresentation.Absolute; }
            catch (Exception ex) { _log("Could not switch QA plan to absolute dose: " + ex.Message); }
            var notes = new List<Core.Services.ValidationMessage>();
            return EsapiExtraction.ExtractDose(qa.Dose, region, ToGy(qa.DosePerFraction), progress, ct, notes);
        }

        // ------------------------------------------------------------------ move isocentre
        public Task<QaPlanResult> MoveIsocentreAsync(string courseId, string planId, Vec3 newIsocentre, Box3 doseRegion,
            IProgress<string>? progress = null, CancellationToken ct = default, IProgress<QaProgressEvent>? steps = null) =>
            _worker.RunAsync($"move the isocentre of '{planId}'", app =>
            {
                RequireModifiable();
                var clinical = RequireClinicalPlan();
                var course = RequireCourse(courseId);
                var qa = RequireTaggedPlan(course, planId, clinical.UID);
                RequirePhantomModel(clinical, "the clinical plan");
                RequirePhantomModel(qa, $"QA plan '{planId}'", isQaPlan: true);
                QaPlanTag.TryParse(qa.Comment, out var tag);
                ct.ThrowIfCancellationRequested();
                ct = CancellationToken.None; // from here on, finish this plan (see BuildQaPlan)

                progress?.Report($"{planId}: moving the isocentre to {newIsocentre}...");
                var iso = new VVector(newIsocentre.X, newIsocentre.Y, newIsocentre.Z);
                QaSteps.Run(steps, planId, "Move isocentre", () =>
                {
                    foreach (var b in qa.Beams.ToList())
                    {
                        var ep = b.GetEditableParameters();
                        ep.Isocenter = iso;
                        b.ApplyParameters(ep);
                    }
                    var moved = qa.Beams.Where(b => !b.IsSetupField).Select(b => b.IsocenterPosition.ToVec3()).ToList();
                    if (moved.Any(m => !m.ApproxEquals(newIsocentre, 0.01)))
                        throw new InvalidOperationException($"'{planId}': not all beams are at the new isocentre.");
                }, $"to {newIsocentre}");
                QaSteps.Run(steps, planId, "Save", () => SaveIfAuto(app, $"moving the isocentre of '{planId}'"));

                bool reference = tag?.IsReferenceField == true;
                var messages = (reference ? CalculateReferenceField(qa, planId, progress, ct, steps)
                                          : CalculateWithClinicalMus(clinical, qa, planId, progress, ct, steps)).ToList();
                var dose = QaSteps.Run(steps, planId, "Read calculated dose", () => ExtractQaDose(qa, doseRegion, progress, ct));
                QaSteps.Run(steps, planId, "Save", () => SaveIfAuto(app, $"recalculating '{planId}'"));
                return new QaPlanResult
                {
                    CourseId = course.Id, PlanId = qa.Id, Orientation = tag?.Orientation ?? ArrayOrientation.Deg0, Isocentre = newIsocentre,
                    CalculationSucceeded = true, Messages = messages, Dose = dose, IsReferenceField = reference,
                };
            });

        // ------------------------------------------------------------------ rename
        public Task RenameQaPlanAsync(string courseId, string planId, string newPlanId, CancellationToken ct = default) =>
            _worker.RunAsync($"rename '{planId}'", app =>
            {
                RequireModifiable();
                var clinical = RequireClinicalPlan();
                var course = RequireCourse(courseId);
                var plan = RequireTaggedPlan(course, planId, clinical.UID);
                newPlanId = (newPlanId ?? "").Trim();
                if (newPlanId.Length == 0 || newPlanId.Length > QaPlanNaming.MaxIdLength)
                    throw new InvalidOperationException($"Plan IDs are 1 to {QaPlanNaming.MaxIdLength} characters.");
                if (course.PlanSetups.Any(p => p != plan && string.Equals(p.Id, newPlanId, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"'{newPlanId}' already exists in course '{course.Id}'.");
                plan.Id = newPlanId;
                SaveIfAuto(app, $"renaming '{planId}' to '{newPlanId}'");
                _log($"Renamed {course.Id}/{planId} to '{newPlanId}'.");
                return true;
            });

        // ------------------------------------------------------------------ delete
        public Task DeleteQaPlansAsync(string courseId, IReadOnlyCollection<string> planIds, IProgress<string>? progress = null, CancellationToken ct = default) =>
            _worker.RunAsync($"delete QA plans in '{courseId}'", app =>
            {
                RequireModifiable();
                var clinical = RequireClinicalPlan();
                var course = RequireCourse(courseId);
                // Check every plan before removing any. A refusal halfway used to leave the earlier plans removed but
                // unsaved: still listed in the app, then deleted for good by the next save of any other operation.
                var toDelete = new List<(string Id, ExternalPlanSetup Plan)>();
                foreach (var id in planIds)
                {
                    ct.ThrowIfCancellationRequested();
                    var plan = course.ExternalPlanSetups.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
                    if (plan == null) { progress?.Report($"{id}: not found (already deleted?)."); continue; }
                    CheckTag(plan, id, clinical.UID, "no plans were deleted");
                    if (!course.CanRemovePlanSetup(plan))
                        throw new InvalidOperationException($"Eclipse doesn't allow deleting '{id}' (e.g. approved or has treatment records); no plans were deleted.");
                    toDelete.Add((id, plan));
                }
                foreach (var (id, plan) in toDelete)
                {
                    course.RemovePlanSetup(plan); // don't touch the plan object afterwards (it is disposed)
                    progress?.Report($"Deleted {id}.");
                    _log($"Deleted QA plan {courseId}/{id}.");
                }
                SaveIfAuto(app, "deleting QA plans");
                return true;
            });
    }
}
