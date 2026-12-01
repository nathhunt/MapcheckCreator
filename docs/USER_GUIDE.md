# User guide

The app makes patient-specific QA plans for a single-isocentre SRS plan, measured with the SRS MapCHECK. It suggests
the fewest QA plans that measure every PTV, places the array for each, creates and calculates the plans in Eclipse with
the clinical MUs, and helps fine-tune the array position.

Start it from Eclipse with the clinical plan open: **Tools → Scripts → SrsMcPsqa.Launcher**.

## 1 · Patient & plan

- The patient, course and plan from Eclipse are preselected. Click **Load plan**.
- **QA course**: pick an open course, or **New course** and type its ID (default from Settings, e.g. `PHYS_QA`; `_2`, `_3`, …
  is added if that ID exists). A new course is created with the first QA plan.
- The checks list what the app found (dose, single isocentre, beams; setup fields are ignored). Errors stop here.
- **Find existing QA plans** loads QA plans the app made earlier for the selected plan into Review. It loads the plan first if
  needed.

## 2 · PTVs

- Tick the PTVs to measure. Helper structures (`z*`, `*eval*` by default) are listed but unticked.
- Check each **Rx**: read from the PTV name (e.g. `PTV1_24Gy`, `PTV2_2000cGy`), else the plan prescription. Click a
  value to change it.

## 3 · Array planning

- The app suggests the QA plans (0° = array horizontal, 270° = vertical) and where the array cuts the PTVs. Select a
  plan to see its plane; the PTV table shows each PTV's QA plan, area on the array, diodes in the PTV and diodes ≥ Rx.
- The **QA isocentre** card shows the shift from the MapCHECK user origin (Left/Right, Ant/Post, Sup/Inf, mm and cm).
  It turns **amber/red** with a banner when the couch comes close to the gantry; the panel below gives the clearance per
  beam and, if one helps, a **suggested lateral phantom offset on the couch** for the measurement.
- Move the array with the arrows, by dragging it, or with **Exact position** (QA isocentre from the MapCHECK origin).
  **Reset** undoes your moves. **Change plans…** sets the number of plans, orientations and required PTVs.
- The dose bar on the right sets the colour-wash levels like Eclipse: drag the arrows or type values; **Reset** = 20 %
  to maximum.
- **Create N QA plans**: confirm (couch clearance warnings are listed but don't block). The progress panel shows each
  plan's steps, Eclipse's calculation progress, and the MU check. Cancel stops after the current plan.
- **5×5 constancy field plan** (Settings, on by default): with the QA plans, the app also creates one plan per array
  orientation used, `MC_5x5_0` and/or `MC_5x5_270` (a letter is added if the ID is taken). Each has a 5 × 5 cm jaw field
  (MLC retracted, collimator 0°, couch 0°) per energy of the clinical plan, 100 MU each at the clinical dose rate, with
  the isocentre at the MapCHECK origin (no shift). Gantry 0° on the 0° image, 90° on the 270° image. They're listed under
  **CONSTANCY** below the QA plans (dashed cards); untick it to skip them for this run. Their position is fixed, so there's no
  shift and no couch clearance check.

## 4 · Review & fine-tune

- Each QA plan's calculated dose on the array (one fraction; Rx per fraction). Eclipse's calculation warnings are
  shown in amber.
- **Plan list symbols**: ✓/✗ calculation · ● couch clearance (green, amber, red) · move: amber ✥ = move pending (the new
  shift is shown in amber), grey ✥ = better position found but not used, green ◎ = already at the best position; no symbol =
  not checked yet. 5×5 plans have a dashed outline and a 5×5 tag.
- **Rename**: edit the plan ID at the top of the right panel and click **Rename** (13 characters at most; renamed in Eclipse).
- **Fine-tune** (optional), per plan: **Find a better position** → choose **Use suggested move**, **Enter a move** or
  **Keep position** → the view shows a **preview** (approximate) and the shift and clearance after the move →
  **Move isocentres and recalculate N plans** (footer). **Fine-tune all** checks every plan.
- Plans from an earlier session are marked; **OUT OF DATE** means their beams or MUs no longer match the clinical plan
  (delete and recreate them). **Recalculate this plan** appears for a plan without dose.
- Shifts are rounded. **Round shifts to the nearest** (default 1 mm; e.g. 0.5 mm, 0 = off): every QA isocentre shift
  from the MapCHECK origin, in array planning and after fine-tune, is a multiple of this, both as shown and as used for
  the plan. **Round shifts smaller than** (default 2 mm): any axis of the shift in array planning, or of a suggested or
  entered fine-tune move, smaller than that becomes 0. The arrow buttons always move at least one rounding step.
- **Delete plan** / **Delete all** remove the app's own QA plans from Eclipse (only tagged plans; phantom images stay).
- The 5×5 constancy plans are listed too ("5×5 constancy"), with their dose on the array. They have no PTV table,
  shift or fine-tune; recalculate and delete work as for the other plans.

## At the linac

- Set up the MapCHECK at the QA isocentre shown on the card (shift from the MapCHECK user origin).
- Measure the 5×5 constancy plan with the MapCHECK at the origin (no shift) as the constancy check for this PSQA.
- If the app suggested a lateral phantom offset, place the phantom that far towards the stated side on the couch.

## Settings

Template phantom (patient and image IDs, **Validate**, calculation model), QA course ID, plan ID pattern, collision check
geometry (MapCHECK origin height above the couch is required), shift rounding, optimisation values: these are
**department settings**, the same for everyone using this installation. They're **locked** (greyed out) until you click
the red **Edit department settings…** button and confirm; this needs write access to the app folder. Saving lists the
changes and asks again. The page locks again after Save, Reload, **Lock** or leaving Settings. Theme and log level are
personal and always editable. See [deploy/README.md](../deploy/README.md).

**Calculation model.** Choose the photon dose calculation model the template phantom is set up for (the list shows the
models Eclipse offers for the loaded plan). QA plans use the clinical plan's model, so they're only created or
recalculated for clinical plans calculated with this model. For any other plan, loading it says why, and **Create** and
recalculation are off. Until the model is set, creating QA plans is off.
