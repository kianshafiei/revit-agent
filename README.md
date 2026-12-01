# revit-agent

**An AI agent inside Revit that checks doors, stairs and guarding against the building regulations of the project's country (England or Iran), then marks every element PASS, FAIL or REVIEW.**

This is the deployment half of [design-guidance-agent](https://github.com/kianshafiei/design-guidance-agent). That project answers questions from the documents. This one puts the checks where architects actually work: an architect asks in plain English, and the agent reads the open Revit model, checks each element, and writes the result back into the model.

**Demo video (50 s):** [watch it on kianshafiei.github.io](https://kianshafiei.github.io/#p00)

[![demo video](docs/demo_poster.jpg)](https://kianshafiei.github.io/#p00)

**3D results viewer (Three.js):** after each run the add-in exports the model's walls, doors, stairs and railings as triangle meshes with each element's verdict ([`SceneExport.cs`](src/SceneExport.cs)); [the web viewer](https://kianshafiei.github.io/viewer/) colours them and shows the clause behind each one.

![render](docs/render.jpg)

*AI render (ChatGPT) of the test house, drawn from the real Revit model and the agent's actual results. The screenshots below are the real thing.*

![agent run](docs/agent_run.jpg)

*One run on the demo house: 8 model turns, 17 tool calls. Doors D01–D03 fail and D04 passes; the stair fails on rise and pitch; both railings pass.*

![flagged elements](docs/flagged_plan.jpg)

*After the run, the failing doors and the stair are left selected in the plan (blue). Each element's Comments parameter holds the result and the clause, for example "AD check FAIL: M4(1) Table 1.1, insufficient clear opening width or approach corridor width".*


## On a real project: Villa 001 (Isfahan)

I ran it on Villa 001, a house I designed in Revit and which is being built in Isfahan, against Iran's National Building Regulations, Topic 4.

![Villa 001 run](docs/villa001_run.jpg)

1. **The location was not set.** The model's Revit location was still the default (Boston), so the agent refused to choose a set of regulations and said why ([transcript](docs/villa001_first_run_before_fix.txt)). It went ahead only after I told it the house is in Isfahan.
2. **The first run broke a design rule.** The model skipped the rule-check tools and did the arithmetic itself. It applied the main-entrance-door clause to internal doors, and it said a 900 mm guard satisfies a 1,100 mm requirement.
3. **The fix is in code, not in the prompt.** Each check now records the elements it covered. `flag_elements` refuses any element that has not been checked, and any PASS or FAIL that contradicts its check. On the re-run every verdict came from a rule check ([transcript](docs/villa001_transcript.txt)):
   - Doors: one exterior door was below the 900 mm main-door minimum. The internal doors were marked REVIEW, because Topic 4 sets no clear width for room doors.
   - Stairs: three site stairs (rise 183 mm, going 300 mm) give G + 2R = 666 mm, outside the 630–640 mm range in 4-5-1-7-1.
   - Railings: stair handrails at 900 mm passed. Five unhosted 900 mm guards were checked as floor-edge guarding (1,100 mm) and failed.
4. **What still needs a person.** The agent assumed which exterior door is the main entrance, assumed a 900 mm corridor because it did not measure one, and assumed the unhosted guards sit at a drop of more than 700 mm. These are exactly the calls that need the designer, and the add-in leaves them visible for review.

## How it works

```
Revit (C#, .NET 10)                                        Python service (FastAPI)
┌──────────────────────────────────────────┐   HTTP   ┌───────────────────────────────┐
│ AgentLoop ─► Gemini REST function calling │ ───────► │ /check/door /check/stair      │
│   tools: list_doors  list_stairs          │          │ /check/guarding  /search      │
│          list_railings  room_width        │ ◄─────── │ rules copied from AD K and M  │
│          flag_elements (one Transaction)  │          │ hybrid search over 334 clauses │
└──────────────────────────────────────────┘          └───────────────────────────────┘
```

- **Revit tools are written in C# against the Revit API.**
  - `list_doors` reads the leaf width, Mark, level, and the rooms either side. It reports a clear opening only when the family has a clear-width parameter. Otherwise it estimates leaf width minus 50 mm (Part M treats an 826 mm leaf as a 775 mm opening) and labels the value as an estimate.
  - `list_stairs` reads the actual riser height and tread depth.
  - `list_railings` reads the top rail height and the host.
  - `room_width` measures a corridor's short side.
- **The checks are not done by the model.** The add-in calls the same rule code as the Python project, so the verdicts match the tested rules exactly.
- **Writing is contained.**
  - `flag_elements` is the only tool that changes the model. It writes into Comments inside one named transaction, so Ctrl+Z undoes it, and it selects the failures for review.
  - The model cannot delete or move anything.
  - Any clause id it cites must have come from a tool result in that run, or it is removed.
- **Default assumptions are stated.** Stairs in dwellings are treated as private and doors as M4(1). An unknown door approach is assumed "not head-on", which is the stricter case, and the answer says so.
- **A demo model to test against.** "Build demo model" creates a known case: a hall about 910 mm clear, doors with 686, 762, 838 and 926 mm leaves, and a 12-riser stair to a first floor 2700 mm up, which gives 225 mm risers.

## Result on the demo model

| Element | Measured | Rule | Verdict |
|---|---|---|---|
| D01 (686 leaf) | 636 mm clear (estimated) | AD M Table 1.1: min 750 | FAIL |
| D02 (762 leaf) | 712 mm clear (estimated) | min 750 | FAIL |
| D03 (838 leaf) | 788 mm clear, hall 910 mm, not head-on | a 775 mm door needs a 1050 mm corridor | FAIL |
| D04 (926 leaf) | 876 mm clear, hall 910 mm | an 800 mm door needs a 900 mm corridor | PASS |
| Stair | rise 225, going 240 | AD K Table 1.1: rise ≤ 220, pitch ≤ 42° (43.2°) | FAIL |
| Railings ×2 | 1100 mm | AD K Diagram 3.1: 900 mm on dwelling stairs | PASS |

All six verdicts match a hand check of the same numbers. Each run's full transcript is saved to a text file for audit.

**What I fixed after the first run:**
1. The door family stored its width under a parameter my first lookup missed. The model then worked out widths from the type names, which gave the right numbers but by the wrong route. The tool now reads the width parameter properly.
2. A custom ribbon tab would not activate in Revit 2027, so the buttons moved to the Add-Ins tab.
3. The demo stair first went to the template's 4 m level, which gave 333 mm risers. That is not a realistic test, so it now creates its own 2.7 m level.

## Limits

- **Modal window.** The agent window blocks Revit while it runs. A production version would be modeless and use `ExternalEvent`.
- **Approximate widths.** Corridor width comes from the room's bounding box, so it is exact for rectangular rooms and an overestimate for L-shaped ones. Clear opening widths are estimates unless the family provides them, and those doors should be checked by hand.
- **Narrow scope.** Rules for England (Approved Documents K, M) and Iran (Topic 4, ten clauses). It checks only doors, stairs and guarding. Part M also covers WCs, bedrooms and switch heights, which the add-in does not read yet.

## Build

Requires Revit 2027 and the .NET 10 SDK.

```bat
build.bat            :: dotnet build, then copies the DLL, icons and RevitAgent.addin to %APPDATA%\Autodesk\Revit\Addins\2027
```

Start the guidance service from design-guidance-agent (`uvicorn dga.api:app --port 8000`), put a Gemini API key in `GEMINI_API_KEY` or `Downloads\gemini_key.txt`, open a project, then go to Add-Ins → Design Agent.
