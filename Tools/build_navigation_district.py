"""Bake the district or update its traffic setup, then run local Unity checks."""
import argparse
from pathlib import Path
import shutil
import subprocess

from build_streetscape_comparison import BLENDER, CLONE, LOCAL, PROJECT, ROOT, UNITY, run


AUTHORING = ROOT / "Tools/UnityValidation"
DISTRICT = LOCAL / "NavigationDistrict"
REPORTS = Path("Personal/NavigationDistrict")
TRAFFIC_OUTPUTS = ("traffic-authoring.txt", "traffic-play-check.txt", "traffic-arterial.png",
                   "traffic-narrow.png", "traffic-school-crossing.png", "traffic-sidewalk.png", "traffic-turn-lanes.png")


def check_traffic(reports, destination):
    report = reports / "traffic-play-check.txt"
    report.unlink(missing_ok=True)
    run([UNITY, "-batchmode", "-force-d3d11", "-projectPath", CLONE, "-executeMethod",
         "NavigationDistrictTrafficCheck.Run", "-logFile", reports / "traffic-play.log"],
        reports / "traffic-play-process.log", 235)
    result = report.read_text(encoding="utf-8-sig")
    if not result.startswith("PASS\n"):
        raise RuntimeError(result)
    print(result, flush=True)
    destination.mkdir(parents=True, exist_ok=True)
    for name in TRAFFIC_OUTPUTS:
        shutil.copy2(reports / name, destination / name)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--write-back", action="store_true")
    bake_mode = parser.add_mutually_exclusive_group()
    bake_mode.add_argument("--check-only", action="store_true")
    bake_mode.add_argument("--signals-only", action="store_true")
    bake_mode.add_argument("--traffic-only", action="store_true")
    bake_mode.add_argument("--hazards-only", action="store_true")
    args = parser.parse_args()
    source = PROJECT / LOCAL / "TrafficPreview/KoboTraffic.unity"
    if not source.is_file():
        raise FileNotFoundError(f"Build the local Kobo traffic scene first: {source}")

    reports = CLONE / REPORTS
    reports.mkdir(parents=True, exist_ok=True)
    editor = CLONE / "Assets/Editor"
    if not args.check_only:
        for folder in ("Assets", "Packages", "ProjectSettings"):
            shutil.copytree(PROJECT / folder, CLONE / folder, dirs_exist_ok=True)
        editor.mkdir(exist_ok=True)
        (reports.parent / "VehiclePreview").mkdir(exist_ok=True)
        if not (args.signals_only or args.traffic_only or args.hazards_only):
            run([BLENDER, "--background", "--factory-startup", "--python-exit-code", "1", "--python",
                 ROOT / "Tools/Blender/prepare_navigation_apartment.py", "--",
                 PROJECT / LOCAL / "Kobo/models/tb_shop_house_3f_01.fbx", CLONE / DISTRICT / "JoinedApartment.fbx"],
                reports / "apartment-blender.log", 90)
        for name in ("NavigationDistrictBuilder.cs", "NavigationDistrictBlocks.cs", "NavigationDistrictApartment.cs",
                     "NavigationDistrictCorner.cs", "NavigationDistrictMapBake.cs", "NavigationDistrictHousing.cs", "NavigationDistrictStreetDetails.cs",
                     "NavigationDistrictFrontageInfill.cs", "NavigationDistrictCornerInfill.cs", "NavigationDistrictSouthHousing.cs",
                     "NavigationPilotBuilder.cs", "NavigationPilotPlayCheck.cs", "NavigationDistrictSignals.cs",
                     "GridRoadGeometry.cs", "UrbanVehiclePreviewBuilder.cs", "NavigationDistrictPlayCheck.cs",
                     "NavigationDistrictTraffic.cs", "NavigationDistrictPedestrians.cs", "NavigationDistrictTrafficCheck.cs",
                     "NavigationDistrictHazards.cs", "NavigationDistrictHazardCheck.cs"):
            shutil.copy2(AUTHORING / name, editor / name)
        shutil.copy2(AUTHORING / "NavigationDistrictLayout.json", reports / "layout.json")
        author_method = ("RunHazardRefresh" if args.hazards_only else "RunTrafficRefresh" if args.traffic_only
                         else "RunSignalRefresh" if args.signals_only else "Run")
        run([UNITY, "-batchmode", "-force-d3d11", "-projectPath", CLONE, "-executeMethod",
             f"NavigationDistrictBuilder.{author_method}", "-quit", "-logFile", reports / "author.log"],
            reports / "author-process.log", 160)
        if not (args.signals_only or args.traffic_only or args.hazards_only):
            print((reports / "authoring.txt").read_text(encoding="utf-8-sig"), flush=True)

    if args.hazards_only:
        report = reports / "hazard-play-check.txt"
        report.unlink(missing_ok=True)
        run([UNITY, "-batchmode", "-force-d3d11", "-projectPath", CLONE, "-executeMethod",
             "NavigationDistrictHazardCheck.Run", "-logFile", reports / "hazard-play.log"],
            reports / "hazard-play-process.log", 125)
        result = report.read_text(encoding="utf-8-sig")
        if not result.startswith("PASS\n"):
            raise RuntimeError(result)
        print(result, flush=True)
        destination = PROJECT / REPORTS
        destination.mkdir(parents=True, exist_ok=True)
        for name in ("hazard-authoring.txt", "hazard-play-check.txt", "hazard-cut-in.png", "hazard-pedestrian.png"):
            shutil.copy2(reports / name, destination / name)
        if args.write_back:
            shutil.copy2(CLONE / DISTRICT / "NavigationDistrict.unity", PROJECT / DISTRICT / "NavigationDistrict.unity")
            print("Installed the verified forward obstacle scene.", flush=True)
        return

    if args.traffic_only:
        check_traffic(reports, PROJECT / REPORTS)
        if args.write_back:
            for item in (CLONE / DISTRICT).glob("ArterialLaneArrows.asset*"):
                shutil.copy2(item, PROJECT / DISTRICT / item.name)
            shutil.copy2(CLONE / DISTRICT / "NavigationDistrict.unity", PROJECT / DISTRICT / "NavigationDistrict.unity")
            print("Installed the verified traffic scene.", flush=True)
        return
    if not (args.signals_only or args.check_only):
        check_traffic(reports, PROJECT / REPORTS)

    if args.check_only:
        shutil.copy2(AUTHORING / "NavigationDistrictPlayCheck.cs", editor / "NavigationDistrictPlayCheck.cs")
        shutil.copy2(AUTHORING / "NavigationPilotPlayCheck.cs", editor / "NavigationPilotPlayCheck.cs")
    pilot_report = reports / "navigation-pilot-check.txt"
    pilot_report.unlink(missing_ok=True)
    run([UNITY, "-batchmode", "-force-d3d11", "-projectPath", CLONE, "-executeMethod",
         "NavigationPilotPlayCheck.Run", "-logFile", reports / "navigation-pilot.log"],
        reports / "navigation-pilot-process.log", 130)
    pilot_result = pilot_report.read_text(encoding="utf-8-sig")
    if not pilot_result.startswith("PASS\n"):
        raise RuntimeError(pilot_result)
    print(pilot_result, flush=True)
    report = reports / "play-check.txt"
    report.unlink(missing_ok=True)
    run([UNITY, "-batchmode", "-nographics", "-projectPath", CLONE, "-executeMethod",
         "NavigationDistrictPlayCheck.Run", "-logFile", reports / "play.log"], reports / "play-process.log", 335)
    result = report.read_text(encoding="utf-8-sig")
    if not result.startswith("PASS\n"):
        raise RuntimeError(result)
    print(result, flush=True)

    destination = PROJECT / REPORTS
    destination.mkdir(parents=True, exist_ok=True)
    for name in ("authoring.txt", "corner-audit.txt", "play-check.txt", "navigation-pilot-check.txt",
                 "navigation-memory-cockpit.png", "navigation-phone-cockpit.png", "navigation-phone-detail.png",
                 "overview.png", "two-turns.png", "right-turns.png",
                 "signal-junction.png", "signal-detail.png", "signal-approach.png",
                 "signal-school-front.png", "signal-school-rear.png", "south-market.png", "fire-alley.png", "apartment-scale.png",
                 "west-corner-main.png", "west-corner-side.png", "alley-flush.png", "alley-drain.png",
                 "north-alleys.png", "north-alleys-eye.png",
                 "east-south-alley-mouth.png", "east-north-alley-mouth.png", "east-choices.png", "north-crosslink.png",
                 "review-connector.png", "north-street-detail.png", "upper-revised.png", "central-blocks.png",
                 "school-front.png", "school-approach.png", "school-rear.png", "school-rear-overhead.png",
                 "block-lanes.png", "block-lanes-eye.png", "south-overhead.png", "south-west-eye.png",
                 "south-centre-eye.png", "south-river-eye.png", "south-offset-overhead.png", "south-offset-eye.png",
                 "west-infill.png", "west-approach.png", "residential-parking.png",
                 "residential-red-corner.png", "residential-red-straight.png", "filled-row-gap.png", "filled-low-corner.png", "filled-signal-corner.png",
                 "filled-east-bend.png", "filled-school-bend.png", "pocket-west-walk.png", "pocket-school-street.png"):
        shutil.copy2(reports / name, destination / name)
    subprocess.run(["powershell.exe", "-NoProfile", "-File", str(ROOT / "Tools/render_navigation_district_map.ps1"),
                    "-Layout", str(reports / "paths.json"), "-Output", str(destination / "layout-map.png")], check=True)
    if args.write_back and args.signals_only:
        target = PROJECT / DISTRICT
        for pattern in ("NavigationDistrict.unity", "Signal*.asset*", "*-SignalSupports.asset*", "Signal*.mat*",
                        "White.asset", "ArterialLaneArrows.asset*"):
            for item in (CLONE / DISTRICT).glob(pattern):
                shutil.copy2(item, target / item.name)
        print("Installed the verified signal meshes and scene.", flush=True)
    elif args.write_back:
        shutil.copytree(CLONE / DISTRICT, PROJECT / DISTRICT, dirs_exist_ok=True)
        metadata = Path(str(DISTRICT) + ".meta")
        shutil.copy2(CLONE / metadata, PROJECT / metadata)
        print("Installed the verified navigation district scene.", flush=True)


if __name__ == "__main__":
    main()
