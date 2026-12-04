import argparse
import json
import os
import re
from pathlib import Path
import tempfile

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from qgis.PyQt.QtCore import QSize
from qgis.PyQt.QtGui import QColor, QImage
from qgis.core import (Qgis, QgsApplication, QgsCoordinateReferenceSystem,
                       QgsMapRendererSequentialJob, QgsMapSettings, QgsProject, QgsRectangle,
                       QgsRuleBasedRenderer)

# Идентификаторы слоёв исходного проекта. Между ними нет разделения по регионам.
LAYERS = [
    ("oceans", "Моря и океаны"), ("relief-types", "Типы рельефа"),
    ("vegetation", "Растительность"), ("ice", "Постоянный лёд и участки без данных"),
    ("relief-shade", "Отмывка рельефа"), ("coast", "Береговая линия"),
    ("natural-lakes", "Природные озёра"), ("regulated-lakes", "Регулируемые озёра"),
    ("reservoirs", "Водохранилища"), ("rivers", "Реки на обзорной карте"),
    ("main-channels", "Основные русла"), ("wide-channels", "Широкие русла"),
    ("historical-roads", "Основные автодороги · исторические"),
    ("osm-roads", "Основные автодороги · OSM"),
    ("historical-rail", "Основные железнодорожные линии · исторические"),
    ("cities", "Города"), ("landmarks", "Ориентиры"),
]


# Масштаб правил QGIS фиксируем независимо от размера мирового растра.
# Толщина линий в пикселях при этом остаётся частью исходного стиля.
STYLE_SCALE = {"rivers": 80_000_000, "wide-channels": 15_000_000, "historical-roads": 8_000_000}


def freeze_rules(rule, scale):
    for child in list(rule.children()):
        if not child.isScaleOK(scale):
            rule.removeChild(child)
            continue
        child.setMinimumScale(0)
        child.setMaximumScale(0)
        expression = child.filterExpression()
        if expression:
            child.setFilterExpression(re.sub(r"@map_scale\b", str(scale), expression))
        freeze_rules(child, scale)


def render(project, layer, width, key):
    scale = STYLE_SCALE.get(key)
    if scale and isinstance(layer.renderer(), QgsRuleBasedRenderer):
        renderer = layer.renderer().clone()
        freeze_rules(renderer.rootRule(), scale)
        layer.setRenderer(renderer)
    settings = QgsMapSettings()
    settings.setLayers([layer])
    settings.setDestinationCrs(QgsCoordinateReferenceSystem("EPSG:4326"))
    settings.setTransformContext(project.transformContext())
    settings.setBackgroundColor(QColor(0, 0, 0, 0))
    settings.setOutputSize(QSize(width, width // 2))
    settings.setExtent(QgsRectangle(-180, -90, 180, 90))
    settings.setFlag(Qgis.MapSettingsFlag.DrawLabeling, False)
    settings.setFlag(Qgis.MapSettingsFlag.Antialiasing, True)
    layer.setScaleBasedVisibility(False)
    job = QgsMapRendererSequentialJob(settings)
    job.start()
    job.waitForFinished()
    if job.errors():
        raise ValueError("; ".join(error.message for error in job.errors()))
    image = job.renderedImage()
    if image.isNull() or not image.hasAlphaChannel():
        raise ValueError("нет RGBA-изображения")
    alpha = image.convertToFormat(QImage.Format_Alpha8)
    if not any(alpha.constBits().asstring(alpha.sizeInBytes())):
        raise ValueError("на мировом масштабе слой полностью прозрачен (проверь правила стиля)")
    return image


def main():
    parser = argparse.ArgumentParser(description="Слои глобуса WARFRONT из исходного проекта QGIS")
    parser.add_argument("project", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--width", type=int, default=4096, choices=[1024, 2048, 4096, 8192])
    parser.add_argument("--only", action="append", choices=[key for key, _ in LAYERS])
    parser.add_argument("--coast-project", type=Path, help="QGZ мирового берега, включая полюса")
    args = parser.parse_args()
    output = args.output.resolve()
    if output.exists():
        parser.error("выходная папка уже существует; исходники и прошлый экспорт не перезаписываются")
    app = QgsApplication([], False)
    app.initQgis()
    project = QgsProject.instance()
    coast_path = args.coast_project or args.project.parent / "Глобус" / "Берег на глобусе.qgz"
    use_coast = args.coast_project is not None or coast_path.is_file()
    picks = [(key, name) for key, name in LAYERS if not args.only or key in args.only]
    # Переиспользуем один экземпляр QgsProject; сначала берег, затем остальная карта.
    source_path = None
    output.parent.mkdir(parents=True, exist_ok=True)
    records, errors = [], []
    with tempfile.TemporaryDirectory(dir=output.parent) as temp:
        bundle = Path(temp) / "bundle"
        bundle.mkdir()
        for key, name in sorted(picks, key=lambda x: x[0] not in ("oceans", "coast")):
            path = coast_path if use_coast and key in ("oceans", "coast") else args.project
            if source_path != path:
                if not project.read(str(path.resolve())):
                    raise ValueError(f"не удалось открыть проект {path.name}")
                source_path = path
            candidates = project.mapLayersByName(name)
            try:
                if len(candidates) != 1:
                    raise ValueError("ожидается один слой с этим именем")
                layer = candidates[0]
                if not layer.isValid() or not layer.crs().isValid():
                    raise ValueError("источник недоступен или CRS некорректен")
                if layer.providerType() not in ("ogr", "gdal"):
                    raise ValueError("разрешены только локальные слои GeoPackage и растры GDAL")
                filename = key + ".png"
                if not render(project, layer, args.width, key).save(str(bundle / filename), "PNG"):
                    raise ValueError("не удалось записать PNG")
                records.append({"id": key, "name": name, "file": filename})
                print(f"OK: {key}", flush=True)
            except ValueError as exc:
                errors.append({"id": key, "error": str(exc)})
                print(f"ERROR: {key}: {exc}", flush=True)
        if not records:
            raise ValueError("ни один слой не экспортирован")
        (bundle / "map-layers.json").write_text(json.dumps({
            "version": 1, "crs": "EPSG:4326", "width": args.width, "height": args.width // 2,
            "layers": sorted(records, key=lambda item: next(i for i, row in enumerate(LAYERS) if row[0] == item["id"])), "errors": errors,
        }, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        bundle.rename(output)
    project.clear()
    return int(bool(errors))


if __name__ == "__main__":
    raise SystemExit(main())
