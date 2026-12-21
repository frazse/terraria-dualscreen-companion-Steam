#include "bottom_claim.h"
#include <QtWidgets>
#include <QtNetwork>
#include <QElapsedTimer>
#include <QJsonDocument>
#include <QJsonObject>
#include <QJsonArray>
#include <QImage>
#include <QPainter>
#include <cstdio>
#include <stdexcept>
#include <utility>

static QJsonObject decode(const QByteArray &data, const QString &token)
{
    if (data.size() > 60000) return {};
    auto doc = QJsonDocument::fromJson(data);
    auto obj = doc.object();
    if (obj.value("version").toInt() != 1 || obj.value("token").toString() != token)
        return {};
    return obj;
}

class MapView : public QWidget {
    QImage map;
    QPoint marker;
public:
    using QWidget::QWidget;
    void reset() { map = QImage(); update(); }
    void accept(const QJsonObject &obj) {
        const int w = obj.value("width").toInt(), h = obj.value("height").toInt();
        if (w <= 0 || h <= 0 || w > 128 || h > 128) return;
        auto raw = QByteArray::fromBase64(obj.value("pixels").toString().toLatin1());
        if (raw.size() != w*h*3) return;
        map = QImage(reinterpret_cast<const uchar*>(raw.constData()), w, h, w*3, QImage::Format_RGB888).copy();
        marker = QPoint(obj.value("x").toInt(), obj.value("y").toInt());
        update();
    }
protected:
    void paintEvent(QPaintEvent *) override {
        QPainter p(this);
        p.fillRect(rect(), QColor("#12181d"));
        if (map.isNull()) {
            p.setPen(QColor("#c1cbd4"));
            p.drawText(rect(), Qt::AlignCenter, "Waiting for explored map…");
            return;
        }
        QSize size = map.size().scaled(this->size(), Qt::KeepAspectRatio);
        QRect target(QPoint((width()-size.width())/2, (height()-size.height())/2), size);
        p.drawImage(target, map);
        QPointF loc(target.x() + (marker.x()+0.5)*target.width()/map.width(),
                    target.y() + (marker.y()+0.5)*target.height()/map.height());
        p.setPen(QPen(Qt::black, 3));
        p.setBrush(QColor("#f3de87"));
        p.drawEllipse(loc, 6, 6);
    }
};

class Panel : public QWidget {
    QString token;
    QUdpSocket socket;
    QElapsedTimer age;
    QLabel *header, *status, *stats, *buffs;
    QProgressBar *hp, *mana;
    QTableWidget *inventory, *gear;
    MapView *map;
    QTimer watchdog;
    QByteArray lastInventory, lastGear;
    bool connected = false;
    static QTableWidget *table() {
        auto *t = new QTableWidget(0, 3);
        t->setHorizontalHeaderLabels({"Slot", "Item", "Qty"});
        t->horizontalHeader()->setSectionResizeMode(0, QHeaderView::ResizeToContents);
        t->horizontalHeader()->setSectionResizeMode(1, QHeaderView::Stretch);
        t->horizontalHeader()->setSectionResizeMode(2, QHeaderView::ResizeToContents);
        t->verticalHeader()->hide();
        t->setEditTriggers(QAbstractItemView::NoEditTriggers);
        t->setSelectionMode(QAbstractItemView::NoSelection);
        t->setAlternatingRowColors(true);
        t->setWordWrap(true);
        t->verticalHeader()->setDefaultSectionSize(35);
        t->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
        QScroller::grabGesture(t->viewport(), QScroller::TouchGesture);
        return t;
    }
    static void updateTable(QTableWidget *t, const QJsonArray &arr, int selected, QByteArray &cache) {
        QByteArray key = QJsonDocument(arr).toJson(QJsonDocument::Compact) + QByteArray::number(selected);
        if (cache == key) return;
        cache = key;
        const int scroll = t->verticalScrollBar()->value();
        t->setUpdatesEnabled(false);
        t->setRowCount(0);
        int row = 0;
        for (auto v : arr) {
            auto slot = v.toObject();
            if (slot.value("stack").toInt() <= 0) continue;
            const int index = slot.value("slot").toInt();
            QString name = slot.value("name").toString();
            if (slot.value("favorite").toBool()) name.prepend("★ ");
            t->insertRow(row);
            t->setItem(row, 0, new QTableWidgetItem(QString::number(index+1)));
            t->setItem(row, 1, new QTableWidgetItem(name));
            t->setItem(row, 2, new QTableWidgetItem(QString::number(slot.value("stack").toInt())));
            if (index == selected)
                for (int c=0;c<3;c++) t->item(row,c)->setBackground(QColor("#3a584f"));
            row++;
        }
        t->verticalScrollBar()->setValue(scroll);
        t->setUpdatesEnabled(true);
    }
    static void setBar(QProgressBar *bar, const QJsonObject &obj, const char* current,
                       const char* maximum, const QString &label) {
        int max = qMax(1, obj.value(maximum).toInt());
        int val = qBound(0, obj.value(current).toInt(), max);
        bar->setRange(0, max);
        bar->setValue(val);
        bar->setFormat(label + "  " + QString::number(val) + " / " + QString::number(max));
    }
    void state(const QJsonObject &obj) {
        if (!connected) qInfo("TerrariaDS connected");
        connected = true;
        age.restart();
        header->setText(obj.value("player").toString() + "  •  " + obj.value("world").toString());
        status->setText(obj.value("dead").toBool() ? "Respawning" : "Live · single-player");
        stats->setText("Defense  " + QString::number(obj.value("defense").toInt()));
        setBar(hp, obj, "health", "maxHealth", "HP");
        setBar(mana, obj, "mana", "maxMana", "Mana");
        updateTable(inventory, obj.value("inventory").toArray(), obj.value("selected").toInt(), lastInventory);
        updateTable(gear, obj.value("equipment").toArray(), -1, lastGear);
        QStringList names;
        for (auto v : obj.value("buffs").toArray()) names << v.toString();
        buffs->setText(names.isEmpty() ? "No active buffs" : names.join(" · "));
    }
public:
    Panel(quint16 port, QString session) : token(std::move(session)) {
        setWindowTitle("Terraria Dual Screen Steam");
        resize(620,540);
        setFont(QFont("Sans Serif", 12));
        setStyleSheet("QWidget{background:#1b2229;color:#edf1f3;} QTabBar::tab{padding:10px 14px;background:#282f38;} QTabBar::tab:selected{background:#36564b;} QTableWidget{background:#202a31;alternate-background-color:#25313a;gridline-color:#37454b;} QHeaderView::section{background:#2d3b44;color:#e0e9e9;padding:5px;border:0;} QProgressBar{border:1px solid #53606a;border-radius:4px;text-align:center;min-height:26px;} QProgressBar#hp::chunk{background:#9e4f54;} QProgressBar#mana::chunk{background:#466ba1;}");
        auto *layout = new QVBoxLayout(this);
        layout->setContentsMargins(10,10,10,10);
        layout->setSpacing(6);
        header = new QLabel("Terraria Dual Screen");
        header->setTextFormat(Qt::PlainText);
        header->setStyleSheet("font-weight:bold;font-size:18px;");
        status = new QLabel("Waiting for tModLoader...");
        layout->addWidget(header);
        layout->addWidget(status);
        hp = new QProgressBar; hp->setObjectName("hp");
        mana = new QProgressBar; mana->setObjectName("mana");
        layout->addWidget(hp); layout->addWidget(mana);
        stats = new QLabel("Defense —");
        layout->addWidget(stats);
        buffs = new QLabel("No active buffs");
        buffs->setTextFormat(Qt::PlainText);
        buffs->setWordWrap(true);
        layout->addWidget(buffs);
        auto *tabs = new QTabWidget;
        inventory = table(); gear = table(); map = new MapView;
        tabs->addTab(inventory, "Inventory");
        tabs->addTab(gear, "Equipment");
        tabs->addTab(map, "Map");
        layout->addWidget(tabs, 1);
        auto *note = new QLabel("Preview · read-only · touch to scroll or switch tabs");
        note->setStyleSheet("color:#a7bac1;font-size:12px;");
        layout->addWidget(note);
        if (!socket.bind(QHostAddress::LocalHost, port, QUdpSocket::DontShareAddress))
            throw std::runtime_error(socket.errorString().toStdString());
        connect(&socket, &QUdpSocket::readyRead, this, [this] {
            while (socket.hasPendingDatagrams()) {
                auto d = socket.receiveDatagram(60001);
                if (d.senderAddress() != QHostAddress::LocalHost) continue;
                auto obj = decode(d.data(),token);
                if (obj.value("kind").toString() == "state") state(obj);
                else if (connected && obj.value("kind").toString() == "map") map->accept(obj);
            }
        });
        connect(&watchdog, &QTimer::timeout, this, [this] {
            if (connected && age.elapsed() > 3500) {
                connected = false;
                status->setText("Waiting for single-player world...");
                header->setText("Terraria Dual Screen");
                stats->setText("Defense —"); buffs->clear();
                hp->reset(); mana->reset(); inventory->setRowCount(0); gear->setRowCount(0);
                lastInventory.clear(); lastGear.clear(); map->reset();
            }
        });
        watchdog.start(500);
    }
};

int main(int argc, char **argv)
{
    QApplication app(argc, argv);
    QCommandLineParser parser;
    parser.addHelpOption();
    parser.addOption({"port", "UDP loopback port", "port"});
    parser.addOption({"fullscreen", "Fullscreen panel"});
    parser.addOption({"claim-bottom", "Claim Armada Gamescope secondary window"});
    parser.addOption({"self-test", "Test protocol decoding"});
    parser.process(app);
    if (parser.isSet("self-test")) {
        if (decode(R"({"version":1,"kind":"state","token":"test"})", "test").isEmpty()) return 1;
        if (!decode(R"({"version":1,"token":"wrong"})", "test").isEmpty()) return 2;
        if (!decode("invalid", "test").isEmpty()) return 3;
        return 0;
    }
    bool ok;
    uint port = parser.value("port").toUInt(&ok);
    QString token = qEnvironmentVariable("TERRARIADS_TOKEN");
    if (!ok || port < 1024 || port > 65535 || token.size() < 16) return 2;
    try {
        Panel panel(static_cast<quint16>(port), token);
        if (parser.isSet("fullscreen")) panel.showFullScreen(); else panel.show();
        if (parser.isSet("claim-bottom") && QGuiApplication::platformName() == "xcb") {
            QTimer::singleShot(100, &panel, [&panel] {
                qInfo("Armada bottom claim: %s", claimBottomWindow(panel.winId()) ? "ok" : "failed");
            });
        }
        return app.exec();
    } catch (const std::exception &e) {
        qCritical("TerrariaDS: %s", e.what()); return 1;
    }
}
