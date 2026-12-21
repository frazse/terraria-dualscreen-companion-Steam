#include "bottom_claim.h"
#include <QtWidgets>
#include <QtNetwork>
#include <QElapsedTimer>
#include <QJsonDocument>
#include <QJsonObject>
#include <QJsonArray>
#include <QImage>
#include <QSet>
#include <QPainter>
#include <cstdio>
#include <stdexcept>
#include <utility>
#include <functional>
#include <cmath>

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
    QPointF marker;
    int originX=0, originY=0, step=1, worldW=0, worldH=0, playerX=0, playerY=0;
    int sequence=0, desiredStep=2, spanX=0, spanY=0, generation=-1, patchCount=0;
    QSet<int> receivedPatches;
    bool active=false;
    QString mode="overview", desiredMode="overview";
    QPoint desiredCenter;
    QPointF dragStart, dragOffset;
    bool dragging=false;
    QRect targetRect() const {
        if(map.isNull()) return {};
        QSize size=map.size().scaled(this->size(),Qt::KeepAspectRatio);
        return QRect(QPoint((width()-size.width())/2,(height()-size.height())/2),size);
    }
    QPoint visibleCenter() const {
        return QPoint(originX+spanX/2,originY+spanY/2);
    }
    void request(QString nextMode,QPoint center,int nextStep) {
        if(worldW<=0 || worldH<=0) return;
        desiredMode=std::move(nextMode);
        desiredCenter=QPoint(qBound(0,center.x(),worldW-1),qBound(0,center.y(),worldH-1));
        desiredStep=qBound(1,nextStep,128);
        ++sequence;
        if(onRequest) onRequest();
        if(onInfo) onInfo("Updating map…");
    }
public:
    using QWidget::QWidget;
    std::function<void()> onRequest;
    std::function<void(const QString&)> onInfo;
    void reset() {
        map=QImage(); worldW=worldH=spanX=spanY=0; if(active || sequence>0) ++sequence; mode=desiredMode="overview"; desiredStep=2;
        generation=-1; patchCount=0; receivedPatches.clear();
        dragging=false; dragOffset={};
        if(onInfo) onInfo("Waiting for explored map…");
        update();
    }
    QColor detailPixelForTest(int x,int y) const { return map.pixelColor(x,y); }
    void setActive(bool value) {
        if(active==value) return;
        active=value; ++sequence;
        if(onRequest) onRequest();
    }
    void position(const QJsonObject &obj) {
        int x=obj.value("playerX").toInt(playerX), y=obj.value("playerY").toInt(playerY);
        if(x==playerX && y==playerY) return;
        playerX=x; playerY=y;
        if(active) { updateInfo(); update(); }
    }
    void updateInfo() {
        if(!onInfo) return;
        QString info=mode=="overview"?"Full world • tap to zoom":mode=="follow"?"Following player • drag to pan":"Map view • drag to pan";
        if(patchCount>0 && receivedPatches.size()<patchCount)
            info+=QString(" • detail %1%").arg(100*receivedPatches.size()/patchCount);
        if(worldW>0) info+=QString(" • X %1 / Y %2").arg(playerX).arg(playerY);
        onInfo(worldW<=0?"Local map preview":info);
    }
    QJsonObject requestPayload() const {
        if(sequence==0) return {};
        return QJsonObject{{"kind","map_view"},{"mode",desiredMode},{"centerX",desiredCenter.x()},
            {"centerY",desiredCenter.y()},{"step",desiredStep},{"seq",sequence},{"active",active}};
    }
    void overview() { request("overview",QPoint(worldW/2,worldH/2),step); }
    void follow() { request("follow",QPoint(playerX,playerY),desiredMode=="overview"?2:desiredStep); }
    void zoom(bool in) {
        if(worldW<=0 || map.isNull()) return;
        int previous=desiredMode=="overview"?step:desiredStep;
        int next=in?qMax(1,previous/2):qMin(128,previous*2);
        int worldStep=qMax((worldW+119)/120,(worldH+99)/100);
        if(!in && next>=worldStep) { overview(); return; }
        QPoint center=desiredMode=="manual"?desiredCenter:QPoint(playerX,playerY);
        request(desiredMode=="follow"?"follow":"manual",center,next);
    }
    void accept(const QJsonObject &obj) {
        const int w=obj.value("width").toInt(),h=obj.value("height").toInt();
        if(w<=0 || h<=0 || w>128 || h>128) return;
        if(obj.value("seq").toInt()<sequence) return;
        auto raw=QByteArray::fromBase64(obj.value("pixels").toString().toLatin1());
        if(raw.size()!=w*h*3) return;
        int incomingGeneration=obj.value("generation").toInt(-1);
        if(incomingGeneration>=0 && generation>incomingGeneration) return;
        int detailW=obj.value("detailWidth").toInt(w), detailH=obj.value("detailHeight").toInt(h);
        if(detailW<=0 || detailH<=0 || detailW>480 || detailH>400) return;
        bool newFrame=map.isNull() || incomingGeneration!=generation || incomingGeneration<0;
        if(newFrame) {
            auto preview=QImage(reinterpret_cast<const uchar*>(raw.constData()),w,h,w*3,QImage::Format_RGB888).copy();
            map=preview.scaled(detailW,detailH,Qt::IgnoreAspectRatio,Qt::FastTransformation).convertToFormat(QImage::Format_RGB32);
            generation=incomingGeneration;
            receivedPatches.clear();
        }
        marker=QPointF(obj.value("x").toDouble(),obj.value("y").toDouble());
        originX=obj.value("originX").toInt(); originY=obj.value("originY").toInt();
        step=qMax(1,obj.value("step").toInt(1)); worldW=obj.value("worldWidth").toInt(); worldH=obj.value("worldHeight").toInt();
        spanX=qMax(1,obj.value("spanX").toInt(w*step)); spanY=qMax(1,obj.value("spanY").toInt(h*step));
        playerX=obj.value("playerX").toInt(); playerY=obj.value("playerY").toInt();
        mode=obj.value("mode").toString("follow");
        patchCount=qBound(0,obj.value("patchCount").toInt(),240);
        if(sequence==0 || desiredMode=="overview") { desiredMode=mode; desiredStep=step; desiredCenter=visibleCenter(); }
        updateInfo();
        update();
    }
    void acceptPatch(const QJsonObject &obj) {
        if(map.isNull() || obj.value("generation").toInt(-1)!=generation || obj.value("seq").toInt()<sequence) return;
        int x=obj.value("patchX").toInt(-1), y=obj.value("patchY").toInt(-1);
        int w=obj.value("width").toInt(),h=obj.value("height").toInt(),index=obj.value("patchIndex").toInt(-1);
        if(x<0 || y<0 || w<=0 || h<=0 || w>32 || h>32 ||
            x+w>map.width() || y+h>map.height() || index<0 || index>=patchCount) return;
        auto raw=QByteArray::fromBase64(obj.value("pixels").toString().toLatin1());
        if(raw.size()!=w*h*3) return;
        QImage patch(reinterpret_cast<const uchar*>(raw.constData()),w,h,w*3,QImage::Format_RGB888);
        QPainter painter(&map); painter.drawImage(x,y,patch); painter.end();
        receivedPatches.insert(index);
        updateInfo(); update();
    }
protected:
    void mousePressEvent(QMouseEvent *e) override {
        if(e->button()!=Qt::LeftButton || worldW<=0 || !targetRect().contains(e->position().toPoint())) return;
        dragging=true; dragStart=e->position(); dragOffset={}; e->accept();
    }
    void mouseMoveEvent(QMouseEvent *e) override {
        if(!dragging) return;
        if(mode!="overview") dragOffset=e->position()-dragStart;
        update(); e->accept();
    }
    void mouseReleaseEvent(QMouseEvent *e) override {
        if(!dragging || e->button()!=Qt::LeftButton) return;
        dragging=false;
        QPointF delta=e->position()-dragStart;
        QRect target=targetRect(); dragOffset={}; update();
        if(target.isEmpty()) return;
        const double tx=double(spanX)/target.width();
        const double ty=double(spanY)/target.height();
        if(std::hypot(delta.x(),delta.y())<8 && mode=="overview") {
            QPoint center(originX+int((e->position().x()-target.x())*tx),
                originY+int((e->position().y()-target.y())*ty));
            request("manual",center,qMax(1,step/4));
        } else if(mode!="overview" && std::hypot(delta.x(),delta.y())>=8) {
            QPoint center=visibleCenter()-QPoint(qRound(delta.x()*tx),qRound(delta.y()*ty));
            request("manual",center,step);
        }
        e->accept();
    }
    void wheelEvent(QWheelEvent *e) override { zoom(e->angleDelta().y()>0); e->accept(); }
    void paintEvent(QPaintEvent *) override {
        QPainter p(this);
        p.fillRect(rect(),QColor("#12181d"));
        if(map.isNull()) {
            p.setPen(QColor("#c1cbd4"));
            p.drawText(rect(),Qt::AlignCenter,"Waiting for explored map…");
            return;
        }
        QRect target=targetRect().translated(dragOffset.toPoint());
        p.drawImage(target,map);
        QPointF fraction=worldW>0?QPointF(double(playerX-originX)/spanX,double(playerY-originY)/spanY):
            QPointF((marker.x()+0.5)/map.width(),(marker.y()+0.5)/map.height());
        if(fraction.x()>=0 && fraction.y()>=0 && fraction.x()<1 && fraction.y()<1) {
            QPointF loc(target.x()+fraction.x()*target.width(),target.y()+fraction.y()*target.height());
            p.setPen(QPen(Qt::black,3)); p.setBrush(QColor("#f3de87")); p.drawEllipse(loc,6,6);
        }
    }
};

class Panel : public QWidget {
    QString token;
    QUdpSocket socket;
    QElapsedTimer age, mapRequestAge;
    quint16 gamePort=0;
    QLabel *header, *status, *stats, *buffs;
    QProgressBar *hp, *mana;
    QTableWidget *inventory, *gear;
    MapView *map;
    QTimer watchdog;
    QJsonArray inventoryData, gearData;
    QJsonArray lastInventory, lastGear;
    int lastSelected=-2, gearSelected=-2;
    QLabel *location;
    static QString slotLabel(int index, bool equipment) {
        if(equipment) {
            if(index<3) return QStringList{"Head","Body","Legs"}.value(index);
            if(index<10) return QString("Accessory %1").arg(index-2);
            if(index<13) return QStringList{"Vanity head","Vanity body","Vanity legs"}.value(index-10);
            if(index<20) return QString("Vanity acc. %1").arg(index-12);
            return QString::number(index+1);
        }
        if(index<10) return QString("Hotbar %1").arg(index+1);
        if(index>=50 && index<=53) return QString("Coin %1").arg(index-49);
        if(index>=54 && index<=57) return QString("Ammo %1").arg(index-53);
        return QString::number(index+1);
    }
    static QColor rarityColor(int rare) {
        switch(rare) {
            case -1:return QColor("#a6a6a6");
            case 1:return QColor("#a0baff");
            case 2:return QColor("#80e695");
            case 3:return QColor("#ffc580");
            case 4:return QColor("#ff9a9a");
            case 5:return QColor("#f6a0d4");
            case 6:return QColor("#ea9bff");
            case 7:return QColor("#a4f6a4");
            case 8:return QColor("#ffe77f");
            case 9:return QColor("#76dffc");
            case 10:return QColor("#ffb85d");
            case 11:return QColor("#ff7777");
            case -11:return QColor("#ffb64c");
            case -12:return QColor("#ffdb72");
            default:return QColor("#edf1f3");
        }
    }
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
    static void updateTable(QTableWidget *t, const QJsonArray &arr, int selected, QJsonArray &cache, int &cachedSelected, bool equipment=false) {
        if (cache == arr && selected == cachedSelected) return;
        cache = arr;
        cachedSelected = selected;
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
            t->setItem(row, 0, new QTableWidgetItem(slotLabel(index,equipment)));
            t->setItem(row, 1, new QTableWidgetItem(name));
            t->setItem(row, 2, new QTableWidgetItem(QString::number(slot.value("stack").toInt())));
            t->item(row,1)->setForeground(rarityColor(slot.value("rare").toInt()));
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
    void sendMapRequest() {
        if(!gamePort) return;
        auto payload=map->requestPayload();
        if(payload.isEmpty()) return;
        payload.insert("version",1); payload.insert("token",token);
        socket.writeDatagram(QJsonDocument(payload).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
        mapRequestAge.restart();
    }
    void state(const QJsonObject &obj) {
        if (!connected) qInfo("TerrariaDS connected");
        connected = true;
        age.restart();
        if(!mapRequestAge.isValid() || mapRequestAge.elapsed()>1000) sendMapRequest();
        header->setText(obj.value("player").toString() + "  •  " + obj.value("world").toString());
        status->setText(obj.value("dead").toBool() ? "Respawning" : "Live · single-player");
        if(hp->isVisible()) {
            stats->setText("Defense  " + QString::number(obj.value("defense").toInt()));
            setBar(hp, obj, "health", "maxHealth", "HP");
            setBar(mana, obj, "mana", "maxMana", "Mana");
        }
        // Partial packets retain the last complete inventory; a full refresh is
        // repeated by the bridge to recover from dropped localhost packets.
        if(obj.contains("inventory")) inventoryData=obj.value("inventory").toArray();
        if(obj.contains("equipment")) gearData=obj.value("equipment").toArray();
        if(inventory->isVisible()) updateTable(inventory, inventoryData, obj.value("selected").toInt(), lastInventory, lastSelected);
        if(gear->isVisible()) updateTable(gear, gearData, -1, lastGear, gearSelected, true);
        if(!location->isVisible()) return;
        QString where;
        if(obj.contains("tileX")) where=QString("Tile %1, %2").arg(obj.value("tileX").toInt()).arg(obj.value("tileY").toInt());
        if(obj.contains("clockMinutes")) {
            int m=obj.value("clockMinutes").toInt();
            where+=QString(" • %1:%2").arg(m/60,2,10,QChar('0')).arg(m%60,2,10,QChar('0'));
        }
        location->setText(where);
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
        status = new QLabel("Waiting for Terraria...");
        layout->addWidget(header);
        layout->addWidget(status);
        hp = new QProgressBar; hp->setObjectName("hp");
        mana = new QProgressBar; mana->setObjectName("mana");
        layout->addWidget(hp); layout->addWidget(mana);
        stats = new QLabel("Defense —");
        layout->addWidget(stats);
        location = new QLabel;
        layout->addWidget(location);
        buffs = new QLabel("No active buffs");
        buffs->setTextFormat(Qt::PlainText);
        buffs->setWordWrap(true);
        layout->addWidget(buffs);
        auto *tabs = new QTabWidget;
        inventory = table(); gear = table(); map = new MapView;
        map->onRequest=[this]{sendMapRequest();};
        auto *mapPage=new QWidget;
        auto *mapLayout=new QVBoxLayout(mapPage);
        mapLayout->setContentsMargins(0,0,0,0); mapLayout->setSpacing(4);
        auto *controls=new QHBoxLayout;
        auto *worldButton=new QPushButton("Full map");
        auto *minusButton=new QPushButton("−");
        auto *plusButton=new QPushButton("+");
        auto *followButton=new QPushButton("Follow");
        for(auto *button:{worldButton,minusButton,plusButton,followButton}) {
            button->setMinimumHeight(36); controls->addWidget(button);
        }
        connect(worldButton,&QPushButton::clicked,map,[this]{map->overview();});
        connect(minusButton,&QPushButton::clicked,map,[this]{map->zoom(false);});
        connect(plusButton,&QPushButton::clicked,map,[this]{map->zoom(true);});
        connect(followButton,&QPushButton::clicked,map,[this]{map->follow();});
        mapLayout->addLayout(controls);
        mapLayout->addWidget(map,1);
        auto *mapInfo=new QLabel("Waiting for explored map…");
        mapInfo->setAlignment(Qt::AlignCenter);
        map->onInfo=[mapInfo](const QString &info){mapInfo->setText(info);};
        mapLayout->addWidget(mapInfo);
        tabs->addTab(inventory, "Inventory");
        tabs->addTab(gear, "Equipment");
        tabs->addTab(mapPage, "Map");
        layout->addWidget(tabs, 1);
        auto *note = new QLabel("Preview · read-only · touch to scroll or switch tabs");
        note->setStyleSheet("color:#a7bac1;font-size:12px;");
        layout->addWidget(note);
        connect(tabs,&QTabWidget::currentChanged,this,[this,tabs,mapPage,note](int index){
            bool mapActive=tabs->widget(index)==mapPage;
            map->setActive(mapActive);
            hp->setVisible(!mapActive); mana->setVisible(!mapActive); stats->setVisible(!mapActive);
            buffs->setVisible(!mapActive); location->setVisible(!mapActive); note->setVisible(!mapActive);
        });
        if (!socket.bind(QHostAddress::LocalHost, port, QUdpSocket::DontShareAddress))
            throw std::runtime_error(socket.errorString().toStdString());
        connect(&socket, &QUdpSocket::readyRead, this, [this] {
            while (socket.hasPendingDatagrams()) {
                auto d = socket.receiveDatagram(60001);
                if (d.senderAddress() != QHostAddress::LocalHost) continue;
                auto obj = decode(d.data(),token);
                if (obj.value("kind").toString() == "state") { gamePort=d.senderPort(); state(obj); }
                else if (connected && obj.value("kind").toString() == "map") map->accept(obj);
                else if (connected && obj.value("kind").toString() == "map_patch") map->acceptPatch(obj);
                else if (connected && obj.value("kind").toString() == "map_pos") map->position(obj);
            }
        });
        connect(&watchdog, &QTimer::timeout, this, [this] {
            if (connected && age.elapsed() > 3500) {
                connected = false; gamePort=0; mapRequestAge.invalidate();
                status->setText("Waiting for single-player world...");
                header->setText("Terraria Dual Screen");
                stats->setText("Defense —"); buffs->clear();
                hp->reset(); mana->reset(); inventory->setRowCount(0); gear->setRowCount(0);
                lastInventory=QJsonArray(); lastGear=QJsonArray(); lastSelected=gearSelected=-2; inventoryData=QJsonArray(); gearData=QJsonArray(); location->clear(); map->reset();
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
        MapView view;
        QJsonObject sample{{"width",2},{"height",2},{"pixels",QString::fromLatin1(QByteArray(12,'a').toBase64())},
            {"worldWidth",4200},{"worldHeight",1200},{"step",35},{"mode","overview"},
            {"originX",0},{"originY",0},{"playerX",1000},{"playerY",200},{"seq",0},
            {"generation",1},{"detailWidth",4},{"detailHeight",4},{"patchCount",1}};
        view.accept(sample);
        QByteArray red;
        for(int i=0;i<4;i++) {red.append(char(255)); red.append(char(0)); red.append(char(0));}
        QJsonObject patch{{"generation",1},{"seq",0},{"patchX",0},{"patchY",0},{"width",2},{"height",2},
            {"patchIndex",0},{"pixels",QString::fromLatin1(red.toBase64())}};
        view.acceptPatch(patch);
        if(view.detailPixelForTest(0,0)!=QColor(255,0,0)) return 7;
        patch.insert("generation",0); patch.insert("pixels",QString::fromLatin1(QByteArray(12,0).toBase64()));
        view.acceptPatch(patch);
        if(view.detailPixelForTest(0,0)!=QColor(255,0,0)) return 8;
        view.follow();
        auto req=view.requestPayload();
        if(req.value("mode").toString()!="follow" || req.value("centerX").toInt()!=1000 || req.value("seq").toInt()!=1) return 4;
        view.zoom(true);
        if(view.requestPayload().value("step").toInt()!=1) return 5;
        view.overview();
        if(view.requestPayload().value("mode").toString()!="overview") return 6;
        view.setActive(true);
        int beforeReset=view.requestPayload().value("seq").toInt();
        view.reset();
        if(view.requestPayload().value("seq").toInt()<=beforeReset) return 9;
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
