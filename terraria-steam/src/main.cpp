#include "bottom_claim.h"
#include "item_icons.h"
#include <QCache>
#include <QtEndian>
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
    // Preview grid requested from the game, shaped like this widget so the map
    // fills the box instead of being letterboxed. About 12000 cells either way.
    int cols=120, rows=100;
    bool updateGrid() {
        if(width()<=0 || height()<=0) return false;
        const double aspect=double(width())/height();
        int c=qRound(std::sqrt(12000*aspect)), r=qRound(12000/double(qMax(1,c)));
        if(c>128) { c=128; r=qRound(128/aspect); }
        if(r>128) { r=128; c=qRound(128*aspect); }
        c=qBound(40,c,128); r=qBound(40,r,128);
        if(c==cols && r==rows) return false;
        cols=c; rows=r;
        return true;
    }
    int worldStepFor() const { return qMax((worldW+cols-1)/cols,(worldH+rows-1)/rows); }
    int sequence=0, desiredStep=2, spanX=0, spanY=0, generation=-1, patchCount=0;
    QSet<int> receivedPatches;
    bool active=false;
    QString mode="overview", desiredMode="overview";
    QPoint desiredCenter;
    QPointF dragStart, dragOffset;
    bool dragging=false, pinching=false;
    qreal pinchScale=1;
    QPointF pinchStart, pinchCenter;
    int visualSequence=-1;
    QList<QPoint> marks;
    int selectedMark=-1;
    bool marking=false;
    // kind is "town", "boss", or a place: "spawn", "bed", "death".
    struct MapNpc { bool boss; int head,x,y,life,lifeMax; QString name, kind; };
    QList<MapNpc> npcs;
    QString hint;
    QElapsedTimer hintAge;
    QTimer longPress;
    QPointF pressPos;
    int npcAt(QPointF pos) const {
        if(worldW<=0) return -1;
        const QRectF target=drawnRect();
        int best=-1; qreal bestDistance=16;
        for(int i=0;i<npcs.size();++i) {
            const QPointF delta=toScreen(QPointF(npcs[i].x,npcs[i].y),target)-pos;
            const qreal distance=std::hypot(delta.x(),delta.y());
            if(distance<bestDistance) { best=i; bestDistance=distance; }
        }
        return best;
    }
    // Map rectangle as currently drawn, including an unfinished drag or pinch.
    QRectF drawnRect() const {
        QRectF target=targetRect();
        target.translate(dragOffset);
        if(pinching || pinchScale!=1)
            target=QRectF(pinchCenter+(target.topLeft()-pinchStart)*pinchScale,target.size()*pinchScale);
        return target;
    }
    QPointF toScreen(QPointF tile,const QRectF &target) const {
        return QPointF(target.x()+(tile.x()-originX)*target.width()/spanX,
                       target.y()+(tile.y()-originY)*target.height()/spanY);
    }
    int markAt(QPointF pos) const {
        if(worldW<=0) return -1;
        const QRectF target=drawnRect();
        int best=-1; qreal bestDistance=20;
        for(int i=0;i<marks.size();++i) {
            const QPointF delta=toScreen(marks[i],target)-pos;
            const qreal distance=std::hypot(delta.x(),delta.y());
            if(distance<bestDistance) { best=i; bestDistance=distance; }
        }
        return best;
    }
    void resetTransform() {
        dragOffset={}; pinchScale=1; visualSequence=-1;
    }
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
    MapView() {
        grabGesture(Qt::PinchGesture);
        longPress.setSingleShot(true); longPress.setInterval(600);
        // Holding still on an explored spot asks the game for that block's map name.
        connect(&longPress,&QTimer::timeout,this,[this]{
            const QRect target=targetRect();
            if(!dragging || target.isEmpty() || worldW<=0 || !onTileQuery) return;
            dragging=false; resetTransform();
            onTileQuery(QPoint(qBound(0,originX+int((pressPos.x()-target.x())*spanX/target.width()),worldW-1),
                               qBound(0,originY+int((pressPos.y()-target.y())*spanY/target.height()),worldH-1)));
            showHint("Looking up block…");
        });
    }
    std::function<void(QPoint)> onTileQuery;
    std::function<QImage(bool,int)> headIcon;
    std::function<QImage(const QString&)> placeIcon;
    void showHint(const QString &text) {
        hint=text; hintAge.restart();
        updateInfo(); update();
        QTimer::singleShot(4100,this,[this]{ if(hintAge.isValid() && hintAge.elapsed()>=4000) { hint.clear(); updateInfo(); } });
    }
    void setNpcs(const QJsonArray &list) {
        npcs.clear();
        for(const auto value:list) {
            const auto o=value.toObject();
            npcs.append({o.value("kind").toString()=="boss",o.value("head").toInt(),o.value("x").toInt(),o.value("y").toInt(),
                         o.value("life").toInt(),o.value("lifeMax").toInt(),o.value("name").toString(),o.value("kind").toString()});
        }
        if(active) update();
    }
    std::function<void()> onRequest;
    std::function<void(const QString&)> onInfo;
    std::function<void(QPoint)> onMark;
    std::function<void()> onMarksChanged;
    static constexpr int MaxMarks=30;
    const QList<QPoint> &waypoints() const { return marks; }
    int selectedWaypoint() const { return selectedMark; }
    bool hasWorld() const { return worldW>0; }
    QPoint player() const { return QPoint(playerX,playerY); }
    void setWaypoints(QList<QPoint> next) {
        marks=std::move(next); selectedMark=-1;
        if(onMarksChanged) onMarksChanged();
        updateInfo(); update();
    }
    void setMarking(bool value) { marking=value; }
    void selectWaypoint(int index) {
        selectedMark=index>=0 && index<marks.size() ? index : -1;
        if(onMarksChanged) onMarksChanged();
        updateInfo(); update();
    }
    // Direction and distance in tiles, for example "379 east, 81 up".
    static QString directionText(QPoint delta) {
        QStringList parts;
        if(delta.x()) parts<<QString("%1 %2").arg(qAbs(delta.x())).arg(delta.x()>0?"east":"west");
        if(delta.y()) parts<<QString("%1 %2").arg(qAbs(delta.y())).arg(delta.y()>0?"down":"up");
        return parts.isEmpty() ? "here" : parts.join(", ");
    }
    // Direction and distance from the player to the selected waypoint, in tiles.
    QString waypointText() const {
        if(selectedMark<0 || selectedMark>=marks.size()) return {};
        return QString("W%1 %2").arg(selectedMark+1).arg(directionText(marks[selectedMark]-QPoint(playerX,playerY)));
    }
    void reset() {
        map=QImage(); worldW=worldH=spanX=spanY=0; npcs.clear(); hint.clear(); if(active || sequence>0) ++sequence; mode=desiredMode="overview"; desiredStep=2;
        generation=-1; patchCount=0; receivedPatches.clear();
        dragging=false; pinching=false; resetTransform();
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
        if(worldW>0 && marking) info="Tap the map to place a waypoint";
        else if(!hint.isEmpty() && hintAge.isValid() && hintAge.elapsed()<4000) info=hint;
        else if(worldW>0 && selectedMark>=0) info+=" • "+waypointText();
        onInfo(worldW<=0?"Local map preview":info);
    }
    QJsonObject requestPayload() const {
        if(sequence==0) return {};
        return QJsonObject{{"kind","map_view"},{"mode",desiredMode},{"centerX",desiredCenter.x()},
            {"centerY",desiredCenter.y()},{"step",desiredStep},{"seq",sequence},{"active",active},{"binaryPatches",true},{"cols",cols},{"rows",rows}};
    }
    void overview() { request("overview",QPoint(worldW/2,worldH/2),step); }
    void follow() { request("follow",QPoint(playerX,playerY),desiredMode=="overview"?2:desiredStep); }
    void zoom(bool in) {
        if(worldW<=0 || map.isNull()) return;
        int previous=desiredMode=="overview"?step:desiredStep;
        int next=in?qMax(1,previous/2):qMin(128,previous*2);
        int worldStep=worldStepFor();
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
        if(detailW<=0 || detailH<=0 || detailW>512 || detailH>512) return;
        bool newFrame=map.isNull() || incomingGeneration!=generation || incomingGeneration<0;
        if(newFrame) {
            auto preview=QImage(reinterpret_cast<const uchar*>(raw.constData()),w,h,w*3,QImage::Format_RGB888).copy();
            map=preview.scaled(detailW,detailH,Qt::IgnoreAspectRatio,Qt::FastTransformation).convertToFormat(QImage::Format_RGB32);
            generation=incomingGeneration;
            if(!pinching && !dragging && obj.value("seq").toInt()>=visualSequence)
                resetTransform();
            receivedPatches.clear();
        }
        marker=QPointF(obj.value("x").toDouble(),obj.value("y").toDouble());
        originX=obj.value("originX").toInt(); originY=obj.value("originY").toInt();
        step=qMax(1,obj.value("step").toInt(1)); worldW=obj.value("worldWidth").toInt(); worldH=obj.value("worldHeight").toInt();
        spanX=qMax(1,obj.value("spanX").toInt(w*step)); spanY=qMax(1,obj.value("spanY").toInt(h*step));
        playerX=obj.value("playerX").toInt(); playerY=obj.value("playerY").toInt();
        mode=obj.value("mode").toString("follow");
        patchCount=qBound(0,obj.value("patchCount").toInt(),256);
        if(sequence==0 || desiredMode=="overview") { desiredMode=mode; desiredStep=step; desiredCenter=visibleCenter(); }
        updateInfo();
        update();
    }
    void acceptPatch(int seq,int incomingGeneration,int index,int x,int y,int w,int h,QByteArrayView pixels) {
        if(map.isNull() || incomingGeneration!=generation || seq<sequence ||
            x<0 || y<0 || w<=0 || h<=0 || w>32 || h>32 ||
            x>map.width()-w || y>map.height()-h || index<0 || index>=patchCount ||
            pixels.size()!=w*h*3) return;
        const auto *rgb=reinterpret_cast<const uchar*>(pixels.data());
        for(int row=0; row<h; ++row) {
            auto *out=reinterpret_cast<QRgb*>(map.scanLine(y+row))+x;
            for(int col=0; col<w; ++col,rgb+=3) out[col]=qRgb(rgb[0],rgb[1],rgb[2]);
        }
        receivedPatches.insert(index);
        updateInfo(); update();
    }
    void acceptPatch(const QJsonObject &obj) {
        const auto raw=QByteArray::fromBase64(obj.value("pixels").toString().toLatin1());
        acceptPatch(obj.value("seq").toInt(),obj.value("generation").toInt(-1),
            obj.value("patchIndex").toInt(-1),obj.value("patchX").toInt(-1),obj.value("patchY").toInt(-1),
            obj.value("width").toInt(),obj.value("height").toInt(),raw);
    }
    void acceptBinaryPatch(QByteArrayView data,QByteArrayView signature) {
        constexpr qsizetype headerFields=7*sizeof(qint32);
        if(data.size()<signature.size()+headerFields || !data.startsWith(signature)) return;
        const auto *header=data.data()+signature.size();
        const auto field=[header](int index){return qFromLittleEndian<qint32>(header+index*sizeof(qint32));};
        acceptPatch(field(0),field(1),field(2),field(3),field(4),field(5),field(6),
            data.sliced(signature.size()+headerFields));
    }
protected:
    void resizeEvent(QResizeEvent *) override {
        // A new shape asks the game for a matching frame.
        if(updateGrid() && worldW>0 && sequence>0)
            request(desiredMode,desiredMode=="follow" ? QPoint(playerX,playerY) : desiredCenter,desiredStep);
    }
    bool event(QEvent *event) override {
        if(event->type()!=QEvent::Gesture) return QWidget::event(event);
        auto *gestures=static_cast<QGestureEvent*>(event);
        auto *pinch=static_cast<QPinchGesture*>(gestures->gesture(Qt::PinchGesture));
        const QRect target=targetRect();
        if(!pinch || target.isEmpty() || worldW<=0) return QWidget::event(event);
        if(pinch->state()==Qt::GestureStarted) {
            resetTransform();
            dragging=false; pinching=true;
            pinchStart=pinch->centerPoint();
        }
        if(!pinching) return QWidget::event(event);
        pinchScale=qBound(0.25,pinch->totalScaleFactor(),4.0);
        pinchCenter=pinch->centerPoint();
        if(pinch->state()==Qt::GestureCanceled) {
            pinching=false;
            resetTransform();
        } else if(pinch->state()==Qt::GestureFinished) {
            pinching=false;
            const int worldStep=worldStepFor();
            const int next=qBound(1,qRound(step/pinchScale),128);
            if(next>=worldStep) {
                overview();
            } else {
                const QPointF anchor(originX+(pinchStart.x()-target.x())*spanX/target.width(),
                                     originY+(pinchStart.y()-target.y())*spanY/target.height());
                const QPointF delta=pinchCenter-target.center();
                const QPointF center=anchor-QPointF(delta.x()*qMin(worldW,cols*next)/target.width(),
                                                     delta.y()*qMin(worldH,rows*next)/target.height());
                request("manual",center.toPoint(),next);
            }
            visualSequence=sequence;
        }
        gestures->accept(pinch); update(); return true;
    }
    void mousePressEvent(QMouseEvent *e) override {
        if(pinching || e->button()!=Qt::LeftButton || worldW<=0 || !targetRect().contains(e->position().toPoint())) return;
        resetTransform(); dragging=true; dragStart=e->position(); pressPos=e->position(); e->accept();
        if(!marking) longPress.start();
    }
    void mouseMoveEvent(QMouseEvent *e) override {
        if(!dragging) return;
        if(QLineF(e->position(),pressPos).length()>=8) longPress.stop();
        if(mode!="overview") dragOffset=e->position()-dragStart;
        update(); e->accept();
    }
    void mouseReleaseEvent(QMouseEvent *e) override {
        longPress.stop();
        if(!dragging || e->button()!=Qt::LeftButton) return;
        dragging=false;
        QPointF delta=e->position()-dragStart;
        QRect target=targetRect();
        if(target.isEmpty()) return;
        const double tx=double(spanX)/target.width();
        const double ty=double(spanY)/target.height();
        const bool tap=std::hypot(delta.x(),delta.y())<8;
        const int hit=tap && !marking ? markAt(e->position()) : -1;
        const int npcHit=tap && !marking && hit<0 ? npcAt(e->position()) : -1;
        if(tap && marking) {
            resetTransform();
            if(target.contains(e->position().toPoint()) && onMark)
                onMark(QPoint(qBound(0,originX+int((e->position().x()-target.x())*tx),worldW-1),
                              qBound(0,originY+int((e->position().y()-target.y())*ty),worldH-1)));
        } else if(hit>=0) {
            resetTransform();
            selectWaypoint(hit==selectedMark ? -1 : hit);
        } else if(npcHit>=0) {
            resetTransform();
            const auto &npc=npcs[npcHit];
            showHint(npc.boss && npc.lifeMax>0 ? QString("%1 • %2 / %3 life").arg(npc.name).arg(npc.life).arg(npc.lifeMax) : npc.name);
        } else if(tap && mode=="overview") {
            QPoint center(originX+int((e->position().x()-target.x())*tx),
                originY+int((e->position().y()-target.y())*ty));
            request("manual",center,qMax(1,step/4));
        } else if(mode!="overview" && std::hypot(delta.x(),delta.y())>=8) {
            QPoint center=visibleCenter()-QPoint(qRound(delta.x()*tx),qRound(delta.y()*ty));
            request("manual",center,step);
            visualSequence=sequence;
        } else {
            resetTransform();
        }
        update(); e->accept();
    }
    void wheelEvent(QWheelEvent *e) override {
        if(e->angleDelta().y()) zoom(e->angleDelta().y()>0);
        e->accept();
    }
    void paintEvent(QPaintEvent *) override {
        QPainter p(this);
        p.fillRect(rect(),QColor("#12181d"));
        if(map.isNull()) {
            p.setPen(QColor("#c1cbd4"));
            p.drawText(rect(),Qt::AlignCenter,"Waiting for explored map…");
            return;
        }
        const QRectF target=drawnRect();
        p.drawImage(target,map);
        if(worldW>0) paintNpcs(p,target);
        if(worldW>0) paintMarks(p,target);
        QPointF fraction=worldW>0?QPointF(double(playerX-originX)/spanX,double(playerY-originY)/spanY):
            QPointF((marker.x()+0.5)/map.width(),(marker.y()+0.5)/map.height());
        if(fraction.x()>=0 && fraction.y()>=0 && fraction.x()<1 && fraction.y()<1) {
            QPointF loc(target.x()+fraction.x()*target.width(),target.y()+fraction.y()*target.height());
            p.setPen(QPen(Qt::black,3)); p.setBrush(QColor("#f3de87")); p.drawEllipse(loc,6,6);
        }
    }
    // Town NPC heads and boss icons from the game's textures; bosses get a health bar.
    void paintNpcs(QPainter &p,const QRectF &target) {
        const QRectF bounds=rect();
        for(const auto &npc:npcs) {
            const QPointF loc=toScreen(QPointF(npc.x,npc.y),target);
            if(!bounds.contains(loc)) continue;
            const bool place=npc.kind=="spawn" || npc.kind=="bed" || npc.kind=="death";
            const QImage icon=place ? (placeIcon ? placeIcon(npc.kind) : QImage()) : headIcon ? headIcon(npc.boss,npc.head) : QImage();
            const qreal size=npc.boss ? 26 : 22;
            QRectF box(0,0,size,size); box.moveCenter(loc);
            if(!icon.isNull()) {
                const QSizeF scaled=QSizeF(icon.size()).scaled(box.size(),Qt::KeepAspectRatio);
                QRectF dest(QPointF(),scaled); dest.moveCenter(loc);
                p.drawImage(dest,icon);
            } else {
                p.setPen(QPen(Qt::black,2)); p.setBrush(npc.boss||npc.kind=="death"?QColor("#d9534f"):place?QColor("#f3de87"):QColor("#9fd36f"));
                p.drawEllipse(loc,6,6);
            }
            if(npc.boss && npc.lifeMax>0) {
                const QRectF bar(box.left(),box.bottom()+1,box.width(),4);
                p.fillRect(bar,QColor(0,0,0,200));
                p.fillRect(QRectF(bar.left(),bar.top(),bar.width()*qBound(0.0,double(npc.life)/npc.lifeMax,1.0),bar.height()),QColor("#d9534f"));
            }
        }
    }
    // Waypoints outside the view are drawn as arrows on the edge, pointing at them.
    void paintMarks(QPainter &p,const QRectF &target) {
        p.setRenderHint(QPainter::Antialiasing);
        const QRectF bounds=QRectF(rect()).adjusted(10,10,-10,-10);
        QFont font=p.font(); font.setPointSize(9); font.setBold(true); p.setFont(font);
        for(int i=0;i<marks.size();++i) {
            const bool chosen=i==selectedMark;
            const QColor fill=chosen?QColor("#ff7a59"):QColor("#59c3ff");
            const QPointF loc=toScreen(marks[i],target);
            p.setPen(QPen(Qt::black,2)); p.setBrush(fill);
            if(bounds.contains(loc)) {
                const qreal r=chosen?9:7;
                p.drawPolygon(QPolygonF{{loc.x(),loc.y()-r},{loc.x()+r,loc.y()},{loc.x(),loc.y()+r},{loc.x()-r,loc.y()}});
                const QString label=QString::number(i+1);
                const QRectF box(loc.x()+r,loc.y()-r-12,30,16);
                p.setPen(Qt::black); p.drawText(box.translated(1,1),label);
                p.setPen(fill); p.drawText(box,label);
                continue;
            }
            const QPointF center=bounds.center();
            const QPointF dir=loc-center;
            const qreal scale=qMin(dir.x()?qAbs(bounds.width()/2/dir.x()):1e9,dir.y()?qAbs(bounds.height()/2/dir.y()):1e9);
            const QPointF edge=center+dir*scale;
            const qreal angle=std::atan2(dir.y(),dir.x());
            const qreal size=chosen?12:8;
            auto at=[&](qreal a,qreal d){return edge+QPointF(std::cos(angle+a)*d,std::sin(angle+a)*d);};
            p.drawPolygon(QPolygonF{at(0,0),at(2.5,size),at(-2.5,size)});
        }
    }
};

// Life and mana as the game's classic hearts and stars, drawn from the installed textures.
class HeartsView : public QWidget {
    QImage heart, goldHeart, star;
    int life=0, lifeMax=100, mana=0, manaMax=20;
    // Partially filled icons fade, as in the game's classic display.
    void row(QPainter &p,const QImage &image,const QImage &alt,int alts,int count,double each,int value,QRect area) {
        if(count<=0) return;
        const int perRow=qMin(count,10), rows=(count+9)/10;
        const int size=qMax(8,qMin(area.width()/perRow,area.height()/rows)-2);
        for(int i=0;i<count;++i) {
            const double fill=qBound(0.0,(value-i*each)/each,1.0);
            const QRect cell(area.x()+(i%10)*(size+2),area.y()+(i/10)*(size+2),size,size);
            const QImage &icon=i<alts && !alt.isNull() ? alt : image;
            p.setOpacity(0.25+0.75*fill);
            if(icon.isNull()) { p.setBrush(QColor(&image==&star ? "#466ba1" : "#c0444c")); p.setPen(Qt::NoPen); p.drawEllipse(cell.adjusted(2,2,-2,-2)); }
            else p.drawImage(cell,icon);
        }
        p.setOpacity(1);
    }
protected:
    void paintEvent(QPaintEvent *) override {
        QPainter p(this);
        const QRect area=rect().adjusted(2,2,-2,-2);
        const int split=area.width()*2/3;
        // 20 life per heart up to 400; above that each golden heart stands for 25.
        const int hearts=qBound(1,lifeMax>400 ? 20 : lifeMax/20,20);
        const int golden=lifeMax>400 ? qBound(0,(lifeMax-400)/5,20) : 0;
        row(p,heart,goldHeart,golden,hearts,double(lifeMax)/hearts,life,QRect(area.x(),area.y(),split-8,area.height()));
        const int stars=qBound(1,manaMax/20,20);
        row(p,star,{},0,stars,double(manaMax)/stars,mana,QRect(area.x()+split,area.y(),area.width()-split,area.height()));
    }
    void mouseReleaseEvent(QMouseEvent *e) override { if(onTap) onTap(); e->accept(); }
public:
    std::function<void()> onTap;
    explicit HeartsView(const QString &images) {
        heart=readTerrariaTexture(QDir(images).filePath("Heart.xnb"));
        goldHeart=readTerrariaTexture(QDir(images).filePath("Heart2.xnb"));
        star=readTerrariaTexture(QDir(images).filePath("Mana.xnb"));
        setMinimumHeight(44);
        setToolTip("Tap to show bars");
    }
    void setValues(int l,int lm,int m,int mm) {
        if(l==life && lm==lifeMax && m==mana && mm==manaMax) return;
        life=l; lifeMax=qMax(1,lm); mana=m; manaMax=qMax(1,mm); update();
    }
};

class ItemGrid : public QWidget {
    bool equipment, chest=false;
    int chestSize=0;
    bool inv() const { return !equipment && !chest; }
    int selected=-1, inspected=-1, moveFrom=-1, moveType=0, trashConfirm=-1;
    // Drag and drop: pressSlot is where the finger went down; while dragging,
    // dropSlot is the slot of this grid under the finger and dropTab the tab.
    int pressSlot=-1, dropSlot=-1;
    QPointF pressPos, ghostPos;
    bool dragging=false;
    QString dropTab, ghostCaption;
    QLabel *ghost=nullptr;
    // Edge gestures: hold a dragged inventory item against a panel edge until it glows.
    // Top drops it, bottom uses or equips it, right trashes it, left toggles favourite.
    QString edge, armedEdge;
    QTimer edgeTimer;
    QWidget *edgeGlow=nullptr;
    QSet<QString> actions;
    int lastTapSlot=-1;
    QElapsedTimer lastTap;
    int categoryFilter=0;
    QPushButton *details, *hold, *move, *equip, *trash, *store, *sort, *stackNearby, *visibility;
    QList<bool> hiddenAccessories;
    bool accessoryHidden(int slot) const { return slot>=0 && slot<hiddenAccessories.size() && hiddenAccessories[slot]; }
    bool hotbarControl=false, inventoryControl=false, equipControl=false, trashControl=false, storeControl=false, sortControl=false;
    static constexpr int TrashSlot=59;
    QHash<int,QJsonObject> items;
    std::function<QImage(const QString&,int)> icon;

    int columns() const { return inv() ? 12 : 10; }
    int rows() const { return chest ? qMax(1,(chestSize+9)/10) : equipment ? 3 : 5; }
    QRect slotArea() const { return rect().adjusted(equipment ? fontMetrics().horizontalAdvance("Equipment") + 12 : 4, inv() ? 20 : 4, -4, -38); }
    int slotAt(int row, int column) const {
        if(chest) { const int slot=row*10+column; return slot<chestSize ? slot : -1; }
        if(equipment) return row*10+column;
        if(column<10) return row*10+column;
        if(row<4) return (column==10 ? 50 : 54)+row;
        return column==10 ? 58 : TrashSlot;
    }
    QString label(int slot) const {
        if(chest) return QString("Chest slot %1").arg(slot+1);
        if(equipment) {
            const QString part=QStringList{"Head","Body","Legs"}.value(slot%10,QString("Accessory %1").arg(slot%10-2));
            return QStringList{"Equipment","Vanity","Dye"}.value(slot/10)+" · "+part;
        }
        if(slot<10) return QString("Hotbar %1").arg(slot+1);
        if(slot<50) return QString("Inventory %1").arg(slot+1);
        if(slot<54) return QString("Coin %1").arg(slot-49);
        if(slot<58) return QString("Ammo %1").arg(slot-53);
        if(slot==TrashSlot) return "Trash";
        return "Cursor item";
    }
public:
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
private:
    // The cursor slot (58) belongs to the game's mouse and is never a move endpoint.
    // Moving to or from the trash slot swaps, so nothing is destroyed.
    bool movable(int slot) const { return (slot>=0 && slot<58) || (slot==TrashSlot && trashControl); }
    void cancelMove() { moveFrom=-1; moveType=0; }
    int slotAtPoint(QPointF at) const {
        const auto area=slotArea();
        if(!area.contains(at.toPoint())) return -1;
        const auto pos=at-area.topLeft();
        return slotAt(qBound(0,int(pos.y()*rows()/area.height()),rows()-1),qBound(0,int(pos.x()*columns()/area.width()),columns()-1));
    }
    bool canDrag(int slot) const {
        if(!items.contains(slot)) return false;
        if(chest) return storeControl;
        if(equipment) return equipControl;
        return movable(slot) && (inventoryControl || equipControl || storeControl);
    }
    bool canDropOn(int slot) const {
        return inv() && inventoryControl && slot!=pressSlot && movable(slot) && movable(pressSlot);
    }
    // What dropping on a tab does, reusing the slot buttons' actions; empty when nothing.
    QString tabAction(const QString &tab, bool run) {
        const auto item=items.value(pressSlot);
        const int type=item.value("type").toInt();
        if(item.isEmpty()) return {};
        if(inv() && tab=="equipment" && equipControl && movable(pressSlot) && item.value("equip").toBool()) {
            if(run && onEquip) onEquip("inventory",pressSlot,type);
            return "Equip";
        }
        if(inv() && (tab=="chest" || tab=="sell") && storeControl && pressSlot<58 && !item.value("favorite").toBool()) {
            if(run && onStore) onStore(pressSlot,type);
            return tab=="sell" ? "Sell" : "Store";
        }
        if(equipment && tab=="inventory" && equipControl) {
            if(run && onEquip) onEquip(pressSlot>=20 ? "dye" : "armor",pressSlot>=20 ? pressSlot-20 : pressSlot,type);
            return "Unequip";
        }
        if(chest && tab=="inventory" && storeControl) {
            if(run && onTake) onTake(pressSlot,type);
            return "Take";
        }
        return {};
    }
    // The action for a dragged inventory item held at an edge; empty when not allowed.
    QString edgeAction(const QString &side, bool run) {
        const auto item=items.value(pressSlot);
        if(!inv() || item.isEmpty() || side.isEmpty()) return {};
        const int type=item.value("type").toInt();
        const bool favorite=item.value("favorite").toBool();
        if(side=="top" && actions.contains("drop") && pressSlot<58 && !favorite) {
            if(run && onItemAction) onItemAction("drop",pressSlot,type);
            return "Drop";
        }
        if(side=="bottom" && pressSlot<58) {
            const QString use=item.value("use").toString();
            if(!use.isEmpty() && actions.contains("use")) {
                if(run && onItemAction) onItemAction("use",pressSlot,type);
                return use=="open" ? "Open" : use=="heal" || use=="mana" ? "Drink" : "Use";
            }
            if(equipControl && item.value("equip").toBool()) {
                if(run && onEquip) onEquip("inventory",pressSlot,type);
                return "Equip";
            }
            return {};
        }
        if(side=="right" && trashControl && inventoryControl && pressSlot<58 && !favorite) {
            if(run && onMove) onMove(pressSlot,TrashSlot,type,items.value(TrashSlot).value("type").toInt());
            return "Trash";
        }
        if(side=="left" && actions.contains("favorite") && pressSlot<58) {
            if(run && onItemAction) onItemAction("favorite",pressSlot,type);
            return favorite ? "Unfavourite" : "Favourite";
        }
        return {};
    }
    QString edgeAt(QPointF local) const {
        if(!inv()) return {};
        const QWidget *top=window();
        const QPoint at=mapTo(top,local.toPoint());
        // Generous bands, so a fingertip reaches them easily. The top and bottom bands do not overlap the
        // slots; on the sides a slot under the finger still wins (see mouseMoveEvent).
        constexpr int band=48, side=32;
        if(at.y()<band) return "top";
        if(at.y()>top->height()-band) return "bottom";
        if(at.x()<side) return "left";
        if(at.x()>top->width()-side) return "right";
        return {};
    }
    void showEdgeGlow() {
        QWidget *top=window();
        if(armedEdge.isEmpty()) { if(edgeGlow) edgeGlow->hide(); return; }
        if(!edgeGlow) {
            edgeGlow=new QWidget(top);
            edgeGlow->setAttribute(Qt::WA_TransparentForMouseEvents);
            edgeGlow->setStyleSheet("background:rgba(111,211,255,170);");
        }
        constexpr int thick=16;
        const QRect r=top->rect();
        edgeGlow->setGeometry(armedEdge=="top" ? QRect(0,0,r.width(),thick) : armedEdge=="bottom" ? QRect(0,r.height()-thick,r.width(),thick)
            : armedEdge=="left" ? QRect(0,0,thick,r.height()) : QRect(r.width()-thick,0,thick,r.height()));
        edgeGlow->show(); edgeGlow->raise();
    }
    void showGhost(QPointF local) {
        QWidget *top=window();
        const QString caption=!armedEdge.isEmpty() ? edgeAction(armedEdge,false) :
            dropSlot>=0 ? (items.contains(dropSlot) ? "Swap" : "Move") : tabAction(dropTab,false);
        if(!ghost) {
            ghost=new QLabel(top);
            ghost->setAttribute(Qt::WA_TransparentForMouseEvents);
            ghost->setStyleSheet("background:transparent;");
            ghostCaption="\x01";
        }
        if(caption!=ghostCaption) {
            ghostCaption=caption;
            QPixmap picture(96,92);
            picture.fill(Qt::transparent);
            QPainter painter(&picture);
            painter.setRenderHint(QPainter::Antialiasing);
            painter.setBrush(QColor(16,21,26,200));
            painter.setPen(QPen(caption.isEmpty() ? QColor("#5d6d74") : QColor("#6fd3ff"),2));
            painter.drawRoundedRect(QRectF(20,34,56,56),6,6);
            const auto item=items.value(pressSlot);
            const auto sprite=icon("Item",item.value("type").toInt());
            if(!sprite.isNull()) {
                const int frames=qBound(1,item.value("frames").toInt(1),sprite.height());
                const QRect source(0,0,sprite.width(),sprite.height()/frames);
                QRect dest(QPoint(),source.size().scaled(QSize(44,44),Qt::KeepAspectRatio));
                dest.moveCenter(QPoint(48,62));
                painter.drawImage(dest,sprite,source);
            }
            if(!caption.isEmpty()) {
                QFont font=painter.font(); font.setBold(true); painter.setFont(font);
                const QRect band(0,0,96,30);
                painter.setBrush(QColor(16,21,26,220)); painter.setPen(Qt::NoPen);
                painter.drawRoundedRect(band.adjusted(4,0,-4,0),6,6);
                painter.setPen(QColor("#6fd3ff"));
                painter.drawText(band,Qt::AlignCenter,caption);
            }
            painter.end();
            ghost->setPixmap(picture);
            ghost->resize(picture.size());
        }
        // Well above the fingertip, caption on top, so the finger does not cover it.
        // Near the top edge (the tab bar) there is no room above, so go beside it.
        const QPoint at=mapTo(top,local.toPoint());
        const QSize size=ghost->size();
        QPoint place(at.x()-size.width()/2,at.y()-70-size.height());
        if(place.y()<0) {
            place=QPoint(at.x()+60,at.y()-size.height()/2);
            if(place.x()+size.width()>top->width()) place.setX(at.x()-60-size.width());
        }
        place.setX(qBound(0,place.x(),qMax(0,top->width()-size.width())));
        place.setY(qBound(0,place.y(),qMax(0,top->height()-size.height())));
        ghost->move(place);
        ghost->show(); ghost->raise();
    }
    void endDrag() {
        dragging=false; pressSlot=-1; dropSlot=-1; dropTab.clear();
        edge.clear(); armedEdge.clear(); edgeTimer.stop();
        if(edgeGlow) edgeGlow->hide();
        if(ghost) { ghost->deleteLater(); ghost=nullptr; }
        if(onTabHover) onTabHover({});
        updateActions(); update();
    }
    void updateActions() {
        const bool moving=moveFrom>=0;
        details->setVisible(!moving && items.contains(inspected));
        hold->setVisible(!moving && hotbarControl && inv() && inspected>=0 && inspected<10);
        hold->setEnabled(inspected!=selected);
        move->setText(moving ? "Cancel" : "Move");
        move->setVisible(inventoryControl && inv() && (moving || (movable(inspected) && items.contains(inspected))));
        // The bridge marks inventory items the game's right-click would equip.
        const bool favorite=items.value(inspected).value("favorite").toBool();
        equip->setVisible(!moving && items.contains(inspected) && (chest ? storeControl && !favorite : equipControl &&
            (equipment || (movable(inspected) && items.value(inspected).value("equip").toBool()))));
        // With a container open, the game's quick action turns from trash into a transfer.
        store->setVisible(!moving && storeControl && inv() && inspected>=0 && inspected<58 &&
            items.contains(inspected) && !favorite);
        // Quick trash, as in the game: never for favorites, and it replaces the trash can's item.
        if(trashConfirm!=inspected) trashConfirm=-1;
        trash->setText(trashConfirm>=0 ? "Replace trash" : "Trash");
        trash->setVisible(!moving && trashControl && !storeControl && inv() && inspected>=0 && inspected<58 &&
            items.contains(inspected) && !favorite);
        // The game's own inventory sort; shown while no item is selected.
        sort->setVisible(!moving && sortControl && inv() && !items.contains(inspected));
        // The game's quick stack to nearby chests; with a chest open the Chest tab has its own.
        stackNearby->setVisible(!moving && inv() && !storeControl && actions.contains("stack_nearby") && !items.contains(inspected));
        // The game's visibility tick exists on accessory slots only.
        visibility->setVisible(equipment && equipControl && inspected>=3 && inspected<10 && inspected<hiddenAccessories.size());
        visibility->setText(accessoryHidden(inspected) ? "Show" : "Hide");
        int right=width()-4;
        for(auto *button:{details,hold,move,equip,trash,store,sort,stackNearby,visibility}) {
            if(button->isHidden()) continue;
            const int w=qMax(64,button->sizeHint().width());
            button->setGeometry(right-w,height()-34,w,30);
            right-=w+4;
        }
    }
protected:
    void mousePressEvent(QMouseEvent *e) override {
        if(e->button()!=Qt::LeftButton) return;
        pressSlot=moveFrom<0 ? slotAtPoint(e->position()) : -1;
        pressPos=e->position();
        e->accept();
    }
    void mouseMoveEvent(QMouseEvent *e) override {
        if(pressSlot<0 || !(e->buttons()&Qt::LeftButton)) return;
        if(!dragging) {
            if(QLineF(e->position(),pressPos).length()<14 || !canDrag(pressSlot)) return;
            dragging=true; inspected=pressSlot; trashConfirm=-1;
            if(onDragStart) onDragStart();
            updateActions();
        }
        const int slot=slotAtPoint(e->position());
        dropSlot=canDropOn(slot) ? slot : -1;
        const QString tab=dropSlot<0 && tabAt ? tabAt(e->globalPosition()) : QString();
        dropTab=tabAction(tab,false).isEmpty() ? QString() : tab;
        if(onTabHover) onTabHover(dropTab);
        // An edge arms after a short hold, so passing near it on the way to a slot does nothing.
        const QString near=dropSlot<0 && dropTab.isEmpty() ? edgeAt(e->position()) : QString();
        const QString side=edgeAction(near,false).isEmpty() ? QString() : near;
        if(side!=edge) {
            edge=side; armedEdge.clear(); showEdgeGlow();
            if(edge.isEmpty()) edgeTimer.stop(); else edgeTimer.start();
        }
        if(!armedEdge.isEmpty()) dropSlot=-1;
        ghostPos=e->position();
        showGhost(e->position());
        update(); e->accept();
    }
    void mouseReleaseEvent(QMouseEvent *e) override {
        if(e->button()!=Qt::LeftButton) return;
        if(dragging) {
            const int from=pressSlot, to=dropSlot;
            if(!armedEdge.isEmpty()) edgeAction(armedEdge,true);
            else if(to>=0 && onMove) { onMove(from,to,items.value(from).value("type").toInt(),items.value(to).value("type").toInt()); inspected=to; }
            else if(!dropTab.isEmpty()) tabAction(dropTab,true);
            endDrag(); e->accept();
            return;
        }
        pressSlot=-1;
        const auto area=slotArea();
        if(!area.contains(e->position().toPoint())) return;
        const int slot=slotAtPoint(e->position());
        // Double-tap a stack: the game's split, half into the first free slot.
        if(moveFrom<0 && inv() && slot>=0 && slot<58 && slot==lastTapSlot && lastTap.isValid() && lastTap.elapsed()<350 &&
           items.value(slot).value("stack").toInt()>1 && actions.contains("split") && onItemAction) {
            onItemAction("split",slot,items.value(slot).value("type").toInt());
            lastTapSlot=-1;
            inspected=slot; updateActions(); update(); e->accept();
            return;
        }
        lastTapSlot=slot; lastTap.restart();
        if(moveFrom>=0) {
            if(slot==moveFrom) cancelMove();
            else if(movable(slot)) {
                if(onMove) onMove(moveFrom,slot,moveType,items.value(slot).value("type").toInt());
                cancelMove();
                inspected=slot;
            }
        } else inspected=slot;
        updateActions();
        update(); e->accept();
    }
    void resizeEvent(QResizeEvent *) override { updateActions(); }
    void paintEvent(QPaintEvent *) override {
        QPainter p(this);
        const QRect area=slotArea();
        if(area.isEmpty()) return;
        if(inv()) {
            p.setPen(QColor("#a7bac1"));
            p.drawText(QRect(area.x(),0,area.width(),20),Qt::AlignVCenter,"Hotbar");
            for(int col=10; col<12; ++col) {
                const int left=area.x()+area.width()*col/12, right=area.x()+area.width()*(col+1)/12;
                const QString name=col==10 ? "Coins" : "Ammo";
                p.drawText(QRect(left,0,right-left,20),Qt::AlignCenter,
                    fontMetrics().elidedText(name,Qt::ElideRight,right-left));
            }
        }
        for(int row=0; row<rows(); ++row) {
            int top=area.y()+row*area.height()/rows(), bottom=area.y()+(row+1)*area.height()/rows();
            if(equipment) {
                p.setPen(QColor("#a7bac1"));
                p.drawText(QRect(4,top,area.x()-8,bottom-top),Qt::AlignVCenter,QStringList{"Equipment","Vanity","Dye"}.at(row));
            }
            for(int col=0; col<columns(); ++col) {
                const int slot=slotAt(row,col);
                if(slot<0) continue;
                int left=area.x()+col*area.width()/columns(), right=area.x()+(col+1)*area.width()/columns();
                QRect cell=QRect(left,top,right-left,bottom-top).adjusted(2,2,-2,-2);
                const auto item=items.value(slot);
                const auto rarity=rarityColor(item.value("rare").toInt());
                p.setBrush(slot==selected ? QColor("#36564b") : row==0&&inv() ? QColor("#293641") : QColor("#202a31"));
                const bool source=slot==moveFrom || (dragging && slot==pressSlot), target=dragging && slot==dropSlot;
                p.setPen(QPen(source||target ? QColor("#6fd3ff") : slot==inspected ? QColor("#f3de87") :
                    item.isEmpty() ? QColor("#37454b") : rarity,source||target ? 3 : slot==inspected ? 2 : 1));
                p.drawRoundedRect(cell,4,4);
                if(item.isEmpty() && slot==TrashSlot && trashControl) {
                    p.setPen(QColor("#5d6d74"));
                    p.drawText(cell,Qt::AlignCenter,fontMetrics().elidedText("Trash",Qt::ElideRight,qMax(0,cell.width()-4)));
                }
                if(item.isEmpty()) continue;
                const auto sprite=icon("Item",item.value("type").toInt());
                if(!sprite.isNull()) {
                    const int frames=qBound(1,item.value("frames").toInt(1),sprite.height());
                    const QRect source(0,0,sprite.width(),sprite.height()/frames);
                    const QSize size=source.size().scaled(cell.size()-QSize(8,8),Qt::KeepAspectRatio);
                    QRect dest(QPoint(),size);
                    dest.moveCenter(cell.center());
                    p.drawImage(dest,sprite,source);
                } else {
                    p.drawText(cell.adjusted(3,3,-3,-3),Qt::AlignCenter,
                        fontMetrics().elidedText(item.value("name").toString(),Qt::ElideRight,qMax(0,cell.width()-6)));
                }
                const auto textArea=cell.adjusted(3,1,-3,-1);
                const int stack=item.value("stack").toInt();
                if(stack>1) {
                    const auto count=QString::number(stack);
                    const int textWidth=fontMetrics().horizontalAdvance(count)+2;
                    p.fillRect(QRect(textArea.right()-textWidth+1,textArea.bottom()-fontMetrics().height()+1,textWidth,fontMetrics().height()),QColor(16,21,26,220));
                    p.setPen(Qt::white);
                    p.drawText(textArea,Qt::AlignRight|Qt::AlignBottom,count);
                }
                if(item.value("favorite").toBool()) {
                    p.setPen(QColor("#ffe77f"));
                    p.drawText(textArea,Qt::AlignLeft|Qt::AlignTop,"★");
                }
                // A filter chip dims backpack items of other kinds, as in the Android companion.
                if(inv() && categoryFilter>0 && slot>=10 && slot<50 && item.value("category").toInt()!=categoryFilter)
                    p.fillRect(cell.adjusted(1,1,-1,-1),QColor(18,24,29,190));
                if(equipment && accessoryHidden(slot)) {
                    p.fillRect(cell.adjusted(1,1,-1,-1),QColor(18,24,29,150));
                    p.setPen(QColor("#a7bac1"));
                    p.drawText(textArea,Qt::AlignLeft|Qt::AlignBottom,"hidden");
                }
            }
        }
        const auto item=items.value(moveFrom>=0 ? moveFrom : inspected);
        p.setPen(item.isEmpty() ? QColor("#a7bac1") : rarityColor(item.value("rare").toInt()));
        QString detail=inspected<0 ? "Tap a slot to inspect" : label(inspected);
        if(moveFrom>=0) detail="Move "+item.value("name").toString()+" · tap a destination slot";
        else if(dragging) detail="Drag "+item.value("name").toString()+(inv() ? " · drop on a slot or a tab" : " · drop on the Inventory tab");
        else if(!item.isEmpty()) {
            detail+=" · "+item.value("name").toString();
            if(item.value("stack").toInt()>1) detail+=QString(" ×%1").arg(item.value("stack").toInt());
            if(item.value("favorite").toBool()) detail+=" ★";
        }
        int available=width()-12;
        for(auto *button:{details,hold,move,equip,trash,store,sort,stackNearby,visibility}) if(!button->isHidden()) available=qMin(available,button->x()-12);
        available=qMax(0,available);
        p.drawText(QRect(6,height()-34,available,30),Qt::AlignVCenter,
            fontMetrics().elidedText(detail,Qt::ElideRight,available));
    }
public:
    std::function<void(const QString&,const QJsonObject&,const QString&)> onDetails;
    std::function<void(int)> onHold;
    std::function<void(int,int,int,int)> onMove;
    std::function<void(const QString&,int,int)> onEquip;
    std::function<void(int,int,int)> onTrash;
    std::function<void(int,int)> onStore, onTake;
    std::function<void()> onSort;
    std::function<void(int)> onVisibility;
    // The panel names the tab under a global point ("inventory", "equipment",
    // "chest", "sell" or empty) and highlights it while an item hovers over it.
    std::function<QString(QPointF)> tabAt;
    // Item window actions by name ("drop", "favorite", "use", "split"), for gestures.
    std::function<void(const QString&,int,int)> onItemAction;
    std::function<void()> onDragStart;
    void setCategoryFilter(int category) { if(categoryFilter!=category) { categoryFilter=category; update(); } }
    void setItemActions(const QSet<QString> &next) { if(actions==next) return; actions=next; updateActions(); update(); }
    std::function<void(const QString&)> onTabHover;
    QPointF slotCenterForTest(int slot) const {
        const auto area=slotArea();
        for(int row=0; row<rows(); ++row) for(int col=0; col<columns(); ++col) if(slotAt(row,col)==slot)
            return QPointF(area.x()+(col+0.5)*area.width()/columns(),area.y()+(row+0.5)*area.height()/rows());
        return {};
    }
    ItemGrid(bool gear, std::function<QImage(const QString&,int)> load) : equipment(gear), icon(std::move(load)) {
        edgeTimer.setSingleShot(true); edgeTimer.setInterval(300);
        connect(&edgeTimer,&QTimer::timeout,this,[this]{
            if(!dragging || edge.isEmpty()) return;
            armedEdge=edge; dropSlot=-1; showEdgeGlow(); showGhost(ghostPos); update();
        });
        details=new QPushButton("Details",this);
        hold=new QPushButton("Hold item",this);
        move=new QPushButton("Move",this);
        equip=new QPushButton(equipment ? "Unequip" : "Equip",this);
        trash=new QPushButton("Trash",this);
        store=new QPushButton("Store",this);
        sort=new QPushButton("Sort",this);
        stackNearby=new QPushButton("Stack to chests",this); stackNearby->hide();
        connect(stackNearby,&QPushButton::clicked,this,[this]{ if(onItemAction) onItemAction("stack_nearby",-1,0); });
        visibility=new QPushButton("Hide",this); visibility->hide();
        connect(visibility,&QPushButton::clicked,this,[this]{ if(onVisibility && inspected>=3 && inspected<10) onVisibility(inspected); });
        details->hide(); hold->hide(); move->hide(); equip->hide(); trash->hide(); store->hide(); sort->hide();
        connect(sort,&QPushButton::clicked,this,[this]{ if(sortControl && onSort) onSort(); });
        connect(store,&QPushButton::clicked,this,[this]{
            const auto item=items.value(inspected);
            if(storeControl && !item.isEmpty() && inspected<58 && onStore) onStore(inspected,item.value("type").toInt());
        });
        connect(trash,&QPushButton::clicked,this,[this]{
            const auto item=items.value(inspected);
            if(!trashControl || item.isEmpty() || inspected>=58 || !onTrash) return;
            const int trashType=items.value(TrashSlot).value("type").toInt();
            // A second tap is required when this would destroy the item already in the trash.
            if(trashType>0 && trashConfirm!=inspected) {
                trashConfirm=inspected;
                const int armed=inspected;
                QTimer::singleShot(3000,this,[this,armed]{
                    if(trashConfirm==armed) { trashConfirm=-1; updateActions(); update(); }
                });
            } else {
                trashConfirm=-1;
                onTrash(inspected,item.value("type").toInt(),trashType);
            }
            updateActions(); update();
        });
        connect(equip,&QPushButton::clicked,this,[this]{
            const auto item=items.value(inspected);
            if(chest) {
                if(storeControl && !item.isEmpty() && onTake) onTake(inspected,item.value("type").toInt());
                return;
            }
            if(!equipControl || item.isEmpty() || !onEquip) return;
            const QString container=!equipment ? "inventory" : inspected>=20 ? "dye" : "armor";
            onEquip(container,equipment && inspected>=20 ? inspected-20 : inspected,item.value("type").toInt());
        });
        connect(move,&QPushButton::clicked,this,[this]{
            if(moveFrom>=0) cancelMove();
            else if(inventoryControl && movable(inspected) && items.contains(inspected)) {
                moveFrom=inspected;
                moveType=items.value(inspected).value("type").toInt();
            }
            updateActions(); update();
        });
        connect(hold,&QPushButton::clicked,this,[this]{
            if(hotbarControl && inspected>=0 && inspected<10 && onHold) onHold(inspected);
        });
        connect(details,&QPushButton::clicked,this,[this]{
            const auto item=items.value(inspected);
            if(!item.isEmpty() && onDetails)
                onDetails(chest ? "chest" : equipment ? (inspected>=20 ? "dye" : "armor") : "inventory",item,label(inspected));
        });
    }
    bool equipControlEnabled() const { return equipControl; }
    void setHotbarControl(bool value) {
        if(hotbarControl==value) return;
        hotbarControl=value;
        updateActions(); update();
    }
    // Chest grids show the open container; Take is the game's shift-click into the inventory.
    void setChestMode() { chest=true; equip->setText("Take"); }
    void setChestSize(int size) {
        size=qBound(0,size,200);
        if(chestSize==size) return;
        chestSize=size;
        if(inspected>=size) inspected=-1;
        updateActions(); update();
    }
    void setHiddenAccessories(const QJsonArray &list) {
        QList<bool> next;
        for(const auto value:list) next<<value.toBool();
        if(next==hiddenAccessories) return;
        hiddenAccessories=next;
        updateActions(); update();
    }
    void setSortControl(bool value) {
        if(sortControl==value) return;
        sortControl=value;
        updateActions(); update();
    }
    void setStoreText(const QString &text) {
        if(store->text()!=text) { store->setText(text); updateActions(); }
    }
    void setStoreControl(bool value) {
        if(storeControl==value) return;
        storeControl=value;
        updateActions(); update();
    }
    void setTrashControl(bool value) {
        if(trashControl==value) return;
        trashControl=value;
        if(!value && moveFrom==TrashSlot) cancelMove();
        updateActions(); update();
    }
    void setEquipControl(bool value) {
        if(equipControl==value) return;
        equipControl=value;
        updateActions(); update();
    }
    void setInventoryControl(bool value) {
        if(inventoryControl==value) return;
        inventoryControl=value;
        if(!value) cancelMove();
        updateActions(); update();
    }
    void setItems(const QJsonArray &data, int activeSlot=-1, const QJsonArray &dyes={}) {
        QHash<int,QJsonObject> next;
        for(auto v:data) {
            const auto item=v.toObject();
            const int slot=item.value("slot").toInt(-1);
            if(slot>=0 && slot<(chest ? chestSize : equipment ? 20 : 60) && item.value("stack").toInt()>0) next.insert(slot,item);
        }
        if(equipment) for(auto v:dyes) {
            const auto item=v.toObject();
            const int slot=item.value("slot").toInt(-1);
            if(slot>=0 && slot<10 && item.value("stack").toInt()>0) next.insert(slot+20,item);
        }
        if(items==next && selected==activeSlot) return;
        items=std::move(next); selected=activeSlot;
        // Abandon a pending move if the picked item left its slot in the game.
        if(moveFrom>=0 && items.value(moveFrom).value("type").toInt()!=moveType) cancelMove();
        if(dragging && !items.contains(pressSlot)) endDrag();
        updateActions();
        update();
    }
    void reset() { inspected=-1; trashConfirm=-1; cancelMove(); if(dragging) endDrag(); pressSlot=-1; setItems({}); updateActions(); update(); }
};

// Screen-edge flashes over the whole panel, as in the Android companion: red when the
// player takes damage, green on a large heal, blue on a large mana change.
class FlashOverlay : public QWidget {
    static constexpr int Channels=3;
    QElapsedTimer clock;
    qint64 at[Channels]={-1,-1,-1};
    double power[Channels]={0,0,0};
    QTimer frame;
public:
    explicit FlashOverlay(QWidget *parent) : QWidget(parent) {
        setAttribute(Qt::WA_TransparentForMouseEvents);
        setAttribute(Qt::WA_NoSystemBackground);
        setAttribute(Qt::WA_TranslucentBackground);
        setStyleSheet("background:transparent;");
        clock.start();
        frame.setInterval(16);
        connect(&frame,&QTimer::timeout,this,[this]{ update(); if(!active()) { frame.stop(); hide(); } });
        hide();
    }
    bool active() const {
        for(int c=0;c<Channels;++c) if(at[c]>=0 && clock.elapsed()-at[c]<420) return true;
        return false;
    }
    void flash(int channel,double strength) {
        if(channel<0 || channel>=Channels) return;
        at[channel]=clock.elapsed(); power[channel]=qBound(0.25,strength,1.0);
        setGeometry(parentWidget()->rect()); show(); raise();
        if(!frame.isActive()) frame.start();
    }
protected:
    void paintEvent(QPaintEvent *) override {
        QPainter p(this);
        static const QColor colors[Channels]={QColor(0xff,0x2a,0x14),QColor(0x3c,0xff,0x5a),QColor(0x3a,0x78,0xff)};
        const QPointF center=rect().center();
        const double radius=std::hypot(width(),height())*0.5;
        for(int c=0;c<Channels;++c) {
            if(at[c]<0) continue;
            const double age=(clock.elapsed()-at[c])/420.0;
            if(age>=1) continue;
            const double strength=power[c]*(1-age)*(1-age);
            QRadialGradient glow(center,radius);
            QColor clear=colors[c]; clear.setAlpha(0);
            QColor edge=colors[c]; edge.setAlphaF(qBound(0.0,strength*0.85,1.0));
            glow.setColorAt(0,clear); glow.setColorAt(0.55,clear); glow.setColorAt(1,edge);
            p.fillRect(rect(),glow);
        }
    }
};

// Interface sounds: a tap on any enabled button or tab plays the game's tick.
class SoundFilter : public QObject {
public:
    std::function<void()> onTap;
    using QObject::QObject;
protected:
    bool eventFilter(QObject *obj, QEvent *event) override {
        if(event->type()!=QEvent::MouseButtonRelease || !onTap) return false;
        auto *mouse=static_cast<QMouseEvent*>(event);
        if(mouse->button()!=Qt::LeftButton) return false;
        auto *widget=qobject_cast<QWidget*>(obj);
        if(!widget || !widget->isEnabled() || !widget->rect().contains(mouse->position().toPoint())) return false;
        if(qobject_cast<QAbstractButton*>(widget) || qobject_cast<QTabBar*>(widget) || dynamic_cast<ItemGrid*>(widget)) onTap();
        return false;
    }
};

// With a touch scroller, the finger that lands to start a scroll also presses
// whatever is under it, so lists select rows while you scroll. Inside scrollable
// areas, hold the press until the finger lifts and deliver it only if the finger
// did not travel: a drag scrolls, a tap clicks.
class TapFilter : public QObject {
public:
    using QObject::QObject;
protected:
    bool eventFilter(QObject *obj, QEvent *event) override {
        if(replaying) return false;
        const auto type=event->type();
        if(type!=QEvent::MouseButtonPress && type!=QEvent::MouseButtonDblClick && type!=QEvent::MouseMove && type!=QEvent::MouseButtonRelease) return false;
        auto *widget=qobject_cast<QWidget*>(obj);
        if(!widget) return false;
        auto *mouse=static_cast<QMouseEvent*>(event);
        if(type==QEvent::MouseButtonPress || type==QEvent::MouseButtonDblClick) {
            if(mouse->button()!=Qt::LeftButton) return false;
            QWidget *area=widget;
            while(area && !QScroller::hasScroller(area)) area=area->parentWidget();
            if(!area) return false;
            target=widget; local=mouse->position(); scene=mouse->scenePosition(); start=mouse->globalPosition();
            device=mouse->pointingDevice();
            // A tap that stops a flick only stops it.
            dragged=QScroller::scroller(area)->state()==QScroller::Scrolling;
            held=true;
            return true;
        }
        if(!held) return false;
        if(type==QEvent::MouseMove) {
            if(QLineF(mouse->globalPosition(),start).length()>12) dragged=true;
            return true;
        }
        if(mouse->button()!=Qt::LeftButton) return false;
        held=false;
        if(!dragged && target) {
            replaying=true;
            QMouseEvent press(QEvent::MouseButtonPress,local,scene,start,Qt::LeftButton,Qt::LeftButton,Qt::NoModifier,device);
            QCoreApplication::sendEvent(target,&press);
            if(target) {
                QMouseEvent release(QEvent::MouseButtonRelease,local,scene,start,Qt::LeftButton,Qt::NoButton,Qt::NoModifier,device);
                QCoreApplication::sendEvent(target,&release);
            }
            replaying=false;
        }
        return true;
    }
private:
    QPointer<QWidget> target;
    QPointF local, scene, start;
    const QPointingDevice *device=nullptr;
    bool held=false, dragged=false, replaying=false;
};

// A backdrop for where the player is, after the Android companion's biome scene: the
// biome's sky colours, rolling hills on the surface, stars at night, rain, and rock
// underground. Dimmed so the panel stays readable.
class Backdrop {
    struct Theme { QColor top, bottom, far, near; };
    static Theme theme(const QString &zone, bool day) {
        if(zone=="underworld") return {QColor("#200808"),QColor("#a02808"),QColor("#5a1408"),QColor("#2a0804")};
        if(zone=="dungeon") return {QColor("#0c1230"),QColor("#2a3a6a"),QColor("#243257"),QColor("#161e3a")};
        if(zone=="mushroom") return {QColor("#0a1a3a"),QColor("#1a3a6a"),QColor("#2a4a8a"),QColor("#143060")};
        if(zone=="caverns") return {QColor("#1c1c24"),QColor("#3c3c4c"),QColor("#2c2c38"),QColor("#181820")};
        if(zone=="underground") return {QColor("#2a2018"),QColor("#54402c"),QColor("#3a2c20"),QColor("#241a12")};
        if(zone=="space") return {QColor("#02030c"),QColor("#0c1448"),QColor("#141c50"),QColor("#0a1034")};
        if(zone=="corruption") return {QColor("#3a2a58"),QColor("#7a5aa0"),QColor("#4a2f6a"),QColor("#2a1a44")};
        if(zone=="crimson") return {QColor("#5a1018"),QColor("#a8383a"),QColor("#7a2a2a"),QColor("#4a1414")};
        Theme t;
        if(zone=="hallow") t={QColor("#8ec6ff"),QColor("#ffd0f0"),QColor("#b68ee0"),QColor("#7ad0c0")};
        else if(zone=="jungle") t={QColor("#4fb06a"),QColor("#c2f0a0"),QColor("#2f7a3a"),QColor("#17562a")};
        else if(zone=="snow") t={QColor("#9cc4ee"),QColor("#e8f4ff"),QColor("#c7dcef"),QColor("#eaf5ff")};
        else if(zone=="desert") t={QColor("#7ab8e8"),QColor("#f4e2a8"),QColor("#d8b66a"),QColor("#bf8f45")};
        else if(zone=="ocean") t={QColor("#6ab0f0"),QColor("#cdeeff"),QColor("#4a98d8"),QColor("#f0dc9c")};
        else t={QColor("#5fa4e8"),QColor("#bfe3ff"),QColor("#4f8a5a"),QColor("#2f6a3c")};
        if(!day) for(QColor *c:{&t.top,&t.bottom,&t.far,&t.near}) *c=c->darker(320);
        return t;
    }
public:
    QString zone="forest";
    bool day=true, rain=false, deep=false;
    bool set(const QJsonObject &env) {
        const QString nextZone=env.value("zone").toString("forest");
        const bool nextDay=env.value("day").toBool(true), nextRain=env.value("rain").toBool(), nextDeep=env.value("deep").toBool();
        if(nextZone==zone && nextDay==day && nextRain==rain && nextDeep==deep) return false;
        zone=nextZone; day=nextDay; rain=nextRain; deep=nextDeep;
        return true;
    }
    void paint(QPainter &p, const QRect &r) const {
        const Theme t=theme(zone,day);
        QLinearGradient sky(r.topLeft(),r.bottomLeft());
        sky.setColorAt(0,t.top); sky.setColorAt(1,t.bottom);
        p.fillRect(r,sky);
        const bool surface=!deep && zone!="dungeon" && zone!="space";
        if((!day && surface) || zone=="space" || zone=="mushroom") {
            // Fixed stars, so the sky does not flicker between repaints.
            quint32 seed=12345;
            p.setPen(Qt::NoPen);
            for(int i=0;i<70;++i) {
                seed=seed*1103515245u+12345u; const int x=r.x()+int(seed%quint32(qMax(1,r.width())));
                seed=seed*1103515245u+12345u; const int y=r.y()+int(seed%quint32(qMax(1,r.height()*2/3)));
                p.setBrush(QColor(255,255,255,zone=="mushroom" ? 90 : 160));
                p.drawEllipse(QPointF(x,y),1.2,1.2);
            }
        }
        const auto hills=[&](QColor color,double base,double amplitude,double wave,double phase){
            QPainterPath path(QPointF(r.left(),r.bottom()));
            for(int x=r.left(); x<=r.right()+8; x+=8)
                path.lineTo(x,r.top()+r.height()*base-amplitude*(std::sin(x*wave+phase)+0.5*std::sin(x*wave*2.3+phase*1.7)));
            path.lineTo(r.right()+8,r.bottom()); path.closeSubpath();
            p.fillPath(path,color);
        };
        if(surface) {
            hills(t.far,0.72,26,0.011,0.4);
            hills(t.near,0.84,18,0.017,2.1);
        } else {
            // Rock: jagged ceiling and floor.
            QPainterPath ceiling(r.topLeft());
            for(int x=r.left(); x<=r.right()+24; x+=24) ceiling.lineTo(x,r.top()+18+((x/24)%3)*12);
            ceiling.lineTo(r.right()+24,r.top()); ceiling.closeSubpath();
            p.fillPath(ceiling,t.near);
            hills(t.far,0.9,14,0.03,1.0);
        }
        if(rain && surface) {
            p.setPen(QPen(QColor(200,220,255,70),1));
            quint32 seed=777;
            for(int i=0;i<90;++i) {
                seed=seed*1103515245u+12345u; const int x=r.x()+int(seed%quint32(qMax(1,r.width())));
                seed=seed*1103515245u+12345u; const int y=r.y()+int(seed%quint32(qMax(1,r.height())));
                p.drawLine(x,y,x-4,y+14);
            }
        }
        // Dim it so text and slots stay readable over it.
        p.fillRect(r,QColor(12,16,20,150));
    }
};

class Panel : public QWidget {
    QString token;
    QByteArray patchSignature;
    QUdpSocket socket;
    QElapsedTimer age, mapRequestAge;
    quint16 gamePort=0;
    QLabel *header, *status, *stats, *buffHint;
    QScrollArea *buffStrip;
    QHBoxLayout *buffLayout;
    QJsonArray shownBuffs;
    QProgressBar *hp, *mana;
    ItemGrid *inventory, *gear;
    MapView *map;
    QTimer watchdog;
    QJsonArray inventoryData, gearData, dyeData, trashData, chestData;
    ItemGrid *chestGrid=nullptr;
    QTabWidget *tabs=nullptr;
    QWidget *inventoryPage=nullptr;
    QWidget *chestPage=nullptr;
    QPushButton *chestSort=nullptr;
    QLabel *chestTitle=nullptr;
    int openChest=-1, chestSize=0;
    QWidget *craftPage=nullptr;
    QListWidget *recipeList=nullptr;
    QLabel *craftInfo=nullptr;
    QPushButton *craftOne=nullptr, *craftTen=nullptr, *craftMax=nullptr, *craftDetails=nullptr;
    QTimer craftRefresh;
    int recipeRequest=0;
    bool craftControl=false;
    QJsonArray shownRecipes;
    QString worldKey;
    int tileRequest=0;
    QPushButton *markButton=nullptr, *markHere=nullptr, *markDelete=nullptr;
    // Waypoints live only in the panel, one list per world, in waypoints.json.
    static QString waypointFile() {
        return QStandardPaths::writableLocation(QStandardPaths::AppDataLocation)+"/waypoints.json";
    }
    static QJsonObject readWaypointStore() {
        QFile file(waypointFile());
        if(!file.open(QIODevice::ReadOnly) || file.size()>1<<20) return {};
        return QJsonDocument::fromJson(file.readAll()).object();
    }
    void loadWaypoints(const QString &key) {
        worldKey=key;
        QList<QPoint> marks;
        for(const auto &value:readWaypointStore().value(key).toArray()) {
            const auto mark=value.toObject();
            if(marks.size()<MapView::MaxMarks) marks<<QPoint(mark.value("x").toInt(),mark.value("y").toInt());
        }
        map->setWaypoints(marks);
    }
    void saveWaypoints() {
        if(worldKey.isEmpty()) return;
        auto store=readWaypointStore();
        QJsonArray list;
        for(const auto &mark:map->waypoints()) list.append(QJsonObject{{"x",mark.x()},{"y",mark.y()}});
        if(list.isEmpty()) store.remove(worldKey); else store.insert(worldKey,list);
        QDir().mkpath(QFileInfo(waypointFile()).path());
        QSaveFile file(waypointFile());
        if(!file.open(QIODevice::WriteOnly)) { qWarning("Cannot save waypoints to %s",qPrintable(waypointFile())); return; }
        file.write(QJsonDocument(store).toJson(QJsonDocument::Indented));
        if(!file.commit()) qWarning("Cannot save waypoints to %s",qPrintable(waypointFile()));
    }
    void addWaypoint(QPoint tile) {
        if(worldKey.isEmpty()) return;
        auto marks=map->waypoints();
        if(marks.size()>=MapView::MaxMarks) { map->setMarking(false); markButton->setChecked(false); return; }
        marks<<tile;
        map->setWaypoints(marks); map->selectWaypoint(marks.size()-1);
        markButton->setChecked(false);
        saveWaypoints();
    }
    void updateMarkButtons() {
        const bool ready=connected && !worldKey.isEmpty() && map->hasWorld();
        const bool room=map->waypoints().size()<MapView::MaxMarks;
        markButton->setEnabled(ready && room); markHere->setEnabled(ready && room);
        markButton->setText(room?"Mark":"Full");
        markDelete->setEnabled(map->selectedWaypoint()>=0);
        if(!markButton->isEnabled()) markButton->setChecked(false);
    }
    QPushButton *bannersButton=nullptr, *claimOne=nullptr, *claimAll=nullptr;
    QListWidget *bannerList=nullptr;
    QWidget *bannerRow=nullptr;
    int bannerRequest=0;
    QJsonArray shownBanners;
    void requestBanners() {
        if(!gamePort || !bannersButton->isChecked()) return;
        auto request=QJsonObject{{"version",1},{"kind","banner_list"},{"token",token},{"requestId",++bannerRequest}};
        socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
    }
    void showBanners(const QJsonObject &obj) {
        if(obj.value("requestId").toInt()!=bannerRequest) return;
        const auto list=obj.value("banners").toArray();
        craftInfo->setText(list.isEmpty() ? "No banners to claim. Kill 50 of a creature to earn its banner." : (list.size()==1 ? QString("1 banner to claim") : QString("%1 banners to claim").arg(list.size())));
        if(list==shownBanners) return;
        shownBanners=list;
        const int keep=bannerList->currentItem() ? bannerList->currentItem()->data(Qt::UserRole).toInt() : -1;
        bannerList->clear();
        for(const auto value:list) {
            const auto b=value.toObject();
            auto *row=new QListWidgetItem(QString("%1  ×%2").arg(b.value("name").toString()).arg(b.value("count").toInt()));
            row->setData(Qt::UserRole,b.value("banner").toInt());
            row->setData(Qt::UserRole+1,b.value("count").toInt());
            const QImage sprite=loadIcon("Item",b.value("type").toInt());
            if(!sprite.isNull()) row->setIcon(QIcon(QPixmap::fromImage(sprite)));
            bannerList->addItem(row);
            if(row->data(Qt::UserRole).toInt()==keep) bannerList->setCurrentItem(row);
        }
        updateBannerButtons();
    }
    void updateBannerButtons() {
        const bool chosen=bannerList->currentItem()!=nullptr;
        claimOne->setEnabled(chosen); claimAll->setEnabled(chosen);
    }
    void claimBanner(bool all) {
        auto *row=bannerList->currentItem();
        if(!row) return;
        sendInventoryRequest({{"kind","banner_claim"},{"banner",row->data(Qt::UserRole).toInt()},
            {"amount",all ? row->data(Qt::UserRole+1).toInt() : 1}});
    }
    void requestRecipes() {
        if(!gamePort || !craftControl || !craftPage->isVisible()) return;
        auto request=QJsonObject{{"version",1},{"kind","craft_list"},{"token",token},{"requestId",++recipeRequest}};
        socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
    }
    void updateCraftButtons() {
        auto *item=recipeList->currentItem();
        const int times=item ? item->data(Qt::UserRole+2).toInt() : 0;
        craftOne->setEnabled(craftControl && times>=1);
        craftTen->setEnabled(craftControl && times>=2);
        craftMax->setEnabled(craftControl && times>=2);
        craftMax->setText(times>=2 ? QString("Craft all (%1)").arg(times) : "Craft all");
        craftDetails->setEnabled(item!=nullptr);
    }
    void showRecipes(const QJsonObject &obj) {
        if(obj.value("requestId").toInt()!=recipeRequest) return;
        const auto recipes=obj.value("recipes").toArray();
        craftInfo->setText(recipes.isEmpty() ? "Nothing can be crafted here with your materials"
            : QString("%1 recipes available%2").arg(recipes.size()).arg(obj.value("truncated").toBool() ? " (list shortened)" : ""));
        // Rebuilding an unchanged list would interrupt touch scrolling.
        if(recipes==shownRecipes) return;
        shownRecipes=recipes;
        const int keep=recipeList->currentItem() ? recipeList->currentItem()->data(Qt::UserRole).toInt() : -1;
        const int scroll=recipeList->verticalScrollBar()->value();
        // Clearing would briefly drop the selection and disable Craft 1, which
        // releases a held button and stops its repeat after the first craft.
        const QSignalBlocker quiet(recipeList);
        recipeList->clear();
        for(const auto v:recipes) {
            const auto r=v.toObject();
            const int stack=r.value("stack").toInt(1), times=r.value("times").toInt();
            QString text=r.value("name").toString();
            if(stack>1) text+=QString(" ×%1").arg(stack);
            text+=QString("  ·  can make %1").arg(times);
            auto *row=new QListWidgetItem(text);
            row->setData(Qt::UserRole,r.value("recipe").toInt());
            row->setData(Qt::UserRole+1,r.value("type").toInt());
            row->setData(Qt::UserRole+2,times);
            row->setData(Qt::UserRole+3,r.value("name").toString());
            row->setForeground(ItemGrid::rarityColor(r.value("rare").toInt()));
            const QImage sprite=loadIcon("Item",r.value("type").toInt());
            if(!sprite.isNull()) {
                const int frames=qBound(1,r.value("frames").toInt(1),sprite.height());
                row->setIcon(QIcon(QPixmap::fromImage(sprite.copy(0,0,sprite.width(),sprite.height()/frames))));
            }
            recipeList->addItem(row);
            if(row->data(Qt::UserRole).toInt()==keep) recipeList->setCurrentItem(row);
        }
        filterRecipes();
        recipeList->verticalScrollBar()->setValue(scroll);
    }
    void craft(int amount) {
        auto *item=recipeList->currentItem();
        if(!item) return;
        const int times=item->data(Qt::UserRole+2).toInt();
        sendInventoryRequest({{"kind","craft"},{"recipe",item->data(Qt::UserRole).toInt()},
            {"type",item->data(Qt::UserRole+1).toInt()},{"amount",amount<0 ? times : qMin(amount,times)}});
    }
    QString chestName;
    static QString containerName(int id, const QString &name) {
        switch(id) {
            case -2: return "Piggy Bank";
            case -3: return "Safe";
            case -4: return "Defender's Forge";
            case -5: return "Void Vault";
            default: return name.isEmpty() ? "Chest" : name;
        }
    }
    // Shows the Chest tab while the game has a container open, and hides it after.
    void setOpenChest(int id) {
        if(id==openChest) return;
        const bool wasOpen=openChest!=-1;
        openChest=id; chestData={}; chestSize=0; chestName.clear();
        chestGrid->reset(); chestGrid->setChestSize(0);
        updateStoreMode();
        const int index=tabs->indexOf(chestPage);
        tabs->setTabVisible(index,id!=-1);
        if(id!=-1) {
            chestTitle->setText(containerName(id,{}));
            if(!wasOpen) tabs->setCurrentWidget(chestPage);
        } else if(tabs->currentWidget()==chestPage) tabs->setCurrentWidget(inventoryPage);
    }
    int selected=-1;
    QLabel *location;
    bool connected=false;
    // Optional biome backdrop behind the whole panel (TERRARIADS_BACKGROUND=1).
    bool backdropOn=qEnvironmentVariable("TERRARIADS_BACKGROUND")=="1";
    Backdrop backdrop;
    // Interface sounds go to the game, which plays its own; flashes follow life and mana.
    FlashOverlay *flashes=nullptr;
    int lastHp=-1, lastMana=-1;
    bool flashesOn=qEnvironmentVariable("TERRARIADS_FLASHES")!="0";
    QString pendingSound;
    int pendingSoundRank=-1;
    void uiSound(const QString &name) {
        // Several in one event (a button that opens a page) play the most specific one.
        const int rank=name=="tick" ? 0 : name=="grab" ? 1 : 2;
        if(rank<pendingSoundRank) return;
        const bool scheduled=!pendingSound.isEmpty();
        pendingSound=name; pendingSoundRank=rank;
        if(scheduled) return;
        QTimer::singleShot(0,this,[this]{
            const QString sound=pendingSound;
            pendingSound.clear(); pendingSoundRank=-1;
            if(!connected || !gamePort) return;
            const QJsonObject request{{"version",1},{"token",token},{"kind","ui_sound"},{"sound",sound}};
            socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
        });
    }
    void watchVitals(const QJsonObject &obj) {
        const int hpNow=obj.value("health").toInt(), hpMax=qMax(1,obj.value("maxHealth").toInt());
        const int manaNow=obj.value("mana").toInt(), manaMax=qMax(1,obj.value("maxMana").toInt());
        if(obj.value("dead").toBool()) { lastHp=lastMana=-1; return; }
        if(flashesOn && flashes && lastHp>=0) {
            if(lastHp-hpNow>=3) flashes->flash(0,0.35+2.2*(lastHp-hpNow)/hpMax);
            else if(hpNow-lastHp>=qMax(20.0,hpMax*0.08)) flashes->flash(1,0.3+1.6*(hpNow-lastHp)/hpMax);
        }
        if(flashesOn && flashes && lastMana>=0 && (lastMana-manaNow>=15 || manaNow-lastMana>=qMax(40.0,manaMax*0.2)))
            flashes->flash(2,0.3+1.6*qAbs(manaNow-lastMana)/manaMax);
        lastHp=hpNow; lastMana=manaNow;
    }
    const QString images=QDir::current().absoluteFilePath("Content/Images");
    QCache<QString,QImage> icons{8*1024*1024};
    QImage loadIcon(const QString &kind,int type) {
        if(type<=0) return {};
        const QString key=kind+'_'+QString::number(type);
        if(auto *cached=icons.object(key)) return *cached;
        const QImage image=readTerrariaTexture(QDir(images).filePath(key+".xnb"));
        icons.insert(key,new QImage(image),qMax(256, int(image.sizeInBytes())));
        return image;
    }
    QWidget *detailsPage=nullptr;
    QTextBrowser *detailText=nullptr;
    int inspectionRequest=0;
    QSet<QString> itemActions;
    HeartsView *hearts=nullptr;
    QPushButton *petButton=nullptr, *lightButton=nullptr, *endBuff=nullptr;
    QList<QPushButton*> loadoutButtons;
    QJsonObject selectedBuff;
    void equipmentExtra(QJsonObject request) {
        request.insert("kind","equipment_extra");
        sendInventoryRequest(request);
    }
    void updateEquipmentExtras(const QJsonObject &obj) {
        if(obj.contains("hiddenAccessories")) gear->setHiddenAccessories(obj.value("hiddenAccessories").toArray());
        const auto toggle=[](QPushButton *button,const QJsonValue &value,const QString &name){
            const QString state=value.toString();
            button->setVisible(!state.isEmpty() && state!="none");
            button->setText(name+(state=="hidden" ? ": off" : ": on"));
        };
        if(obj.contains("pet")) toggle(petButton,obj.value("pet"),"Pet");
        if(obj.contains("light")) toggle(lightButton,obj.value("light"),"Light");
        if(obj.contains("loadouts")) {
            const int count=obj.value("loadouts").toInt(), current=obj.value("loadout").toInt();
            for(int i=0;i<loadoutButtons.size();++i) {
                loadoutButtons[i]->setVisible(i<count);
                loadoutButtons[i]->setChecked(i==current);
            }
        }
    }
    QWidget *vitalsBars=nullptr;
    QScrollArea *infoStrip=nullptr;
    QHBoxLayout *infoLayout=nullptr;
    QJsonArray shownInfo;
    QPushButton *pauseButton=nullptr;
    bool showHearts=false, onMapTab=false, pauseAvailable=false;
    void updateVitalsMode() {
        vitalsBars->setVisible(!onMapTab && !showHearts);
        hearts->setVisible(!onMapTab && showHearts);
    }
    void toggleHearts() {
        showHearts=!showHearts;
        QSettings("terrariads-panel","panel").setValue("vitals/hearts",showHearts);
        updateVitalsMode();
    }
    // Info accessory readings, one tappable chip each; a tap lists them all.
    void refreshInfo(const QJsonArray &info) {
        if(info==shownInfo) return;
        shownInfo=info;
        while(infoLayout->count()>1) {
            auto *item=infoLayout->takeAt(0);
            delete item->widget();
            delete item;
        }
        for(const auto value:info) {
            const auto reading=value.toObject();
            auto *chip=new QToolButton;
            chip->setToolButtonStyle(Qt::ToolButtonTextBesideIcon);
            chip->setText(reading.value("text").toString());
            chip->setAccessibleName(reading.value("name").toString());
            const auto icon=infoIcon(reading.value("icon").toInt());
            if(!icon.isNull()) { chip->setIcon(QPixmap::fromImage(icon)); chip->setIconSize(QSize(20,20)); }
            chip->setMinimumHeight(30);
            connect(chip,&QToolButton::clicked,this,[this]{showInfoList();});
            infoLayout->insertWidget(infoLayout->count()-1,chip);
        }
        infoStrip->setVisible(!onMapTab && !info.isEmpty());
    }
    QImage infoIcon(int index) {
        const QString key=QString("InfoIcon_%1").arg(index);
        if(auto *cached=icons.object(key)) return *cached;
        const QImage image=readTerrariaTexture(QDir(images).filePath("UI/"+key+".xnb"));
        icons.insert(key,new QImage(image),qMax(256,int(image.sizeInBytes())));
        return image;
    }
    void showInfoList() {
        QStringList lines;
        for(const auto value:shownInfo) {
            const auto reading=value.toObject();
            lines<<reading.value("name").toString()+"\n  "+reading.value("text").toString();
        }
        openDetails("Info accessories","");
        detailText->setProperty("waiting",false);
        setDetailText("Info accessories\n\n"+lines.join("\n\n"));
    }
    // The inventory item the details page shows; actions there apply only to it.
    QWidget *itemActionRow=nullptr;
    QPushButton *favoriteButton=nullptr, *splitButton=nullptr, *dropButton=nullptr, *useButton=nullptr;
    int actionSlot=-1, actionType=0, actionStack=0;
    bool actionFavorite=false, dropArmed=false;
    QString actionUse;
    void updateItemActionRow() {
        if(!itemActionRow) return;
        const bool item=actionSlot>=0 && actionSlot<58;
        favoriteButton->setVisible(item && itemActions.contains("favorite"));
        favoriteButton->setText(actionFavorite ? "Unfavourite" : "Favourite");
        splitButton->setVisible(item && itemActions.contains("split") && actionStack>=2);
        dropButton->setVisible(item && itemActions.contains("drop") && !actionFavorite);
        dropButton->setText(dropArmed ? "Tap again to drop" : "Drop");
        useButton->setVisible(item && !actionUse.isEmpty());
        useButton->setText(actionUse=="open" ? "Open" : actionUse=="heal" || actionUse=="mana" ? "Drink" : "Use");
        itemActionRow->setVisible(!favoriteButton->isHidden() || !splitButton->isHidden() ||
            !dropButton->isHidden() || !useButton->isHidden());
    }
    QPushButton *lookupButton=nullptr;
    int lookupType=0;
    QString lookupName;
    QHash<int,QString> lookupNames;
    void setLookup(int type,const QString &name) {
        lookupType=type; lookupName=name;
        lookupButton->setVisible(craftControl && type>0);
    }
    // The Guide's lookup: what makes this item and what it is used in.
    void lookupRecipes() {
        if(!gamePort || lookupType<=0) return;
        const int type=lookupType; const QString name=lookupName;
        const int id=openDetails("Recipes for "+name,"Looking up recipes…");
        auto request=QJsonObject{{"version",1},{"kind","recipe_lookup"},{"token",token},{"requestId",id},{"type",type}};
        socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
    }
    // Any item a recipe makes or uses, found by name; each match links to its lookup.
    void searchItems(const QString &text) {
        if(!gamePort || text.trimmed().isEmpty()) return;
        const int id=openDetails("Look up “"+text.trimmed()+"”","Searching…");
        auto request=QJsonObject{{"version",1},{"kind","item_search"},{"token",token},{"requestId",id},{"text",text.trimmed()}};
        socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
    }
    void showItemSearch(const QJsonObject &obj) {
        if(!detailsPage || !detailsPage->isVisible() || obj.value("requestId").toInt()!=inspectionRequest) return;
        detailText->setProperty("waiting",false);
        auto *doc=detailText->document();
        const auto items=obj.value("items").toArray();
        QString html="<p>"+detailText->property("itemHeading").toString().toHtmlEscaped()+"</p>";
        if(items.isEmpty()) html+="<p>No crafting item has that name.</p>";
        for(const auto value:items) {
            const auto r=value.toObject();
            const int type=r.value("type").toInt();
            lookupNames.insert(type,r.value("name").toString());
            QString icon;
            const QImage sprite=loadIcon("Item",type);
            if(!sprite.isNull()) {
                const int frames=qBound(1,r.value("frames").toInt(1),sprite.height());
                const QUrl url(QString("icon:%1").arg(type));
                doc->addResource(QTextDocument::ImageResource,url,
                    sprite.copy(0,0,sprite.width(),sprite.height()/frames).scaled(28,28,Qt::KeepAspectRatio,Qt::FastTransformation));
                icon=QString("<img src=\"%1\" style=\"vertical-align:middle\"> ").arg(url.toString());
            }
            html+=QString("<p style=\"margin:6px 0\">%1<a href=\"lookup:%2\" style=\"color:#9fe0c0\"><b>%3</b></a></p>")
                .arg(icon).arg(type).arg(r.value("name").toString().toHtmlEscaped());
        }
        detailText->clear();
        detailText->setHtml(html);
        detailText->verticalScrollBar()->setValue(0);
    }
    void showRecipeLookup(const QJsonObject &obj) {
        if(!detailsPage || !detailsPage->isVisible() || obj.value("requestId").toInt()!=inspectionRequest) return;
        detailText->setProperty("waiting",false);
        auto *doc=detailText->document();
        // Each result shows its sprite and links to its own lookup, like browsing the Guide.
        const auto rows=[this,doc](const QJsonArray &list){
            QString html;
            for(const auto value:list) {
                const auto r=value.toObject();
                const int type=r.value("type").toInt();
                lookupNames.insert(type,r.value("name").toString());
                QString name=r.value("name").toString().toHtmlEscaped();
                if(r.value("stack").toInt()>1) name+=QString(" ×%1").arg(r.value("stack").toInt());
                QString icon;
                const QImage sprite=loadIcon("Item",type);
                if(!sprite.isNull()) {
                    const int frames=qBound(1,r.value("frames").toInt(1),sprite.height());
                    const QUrl url(QString("icon:%1").arg(type));
                    doc->addResource(QTextDocument::ImageResource,url,
                        sprite.copy(0,0,sprite.width(),sprite.height()/frames).scaled(28,28,Qt::KeepAspectRatio,Qt::FastTransformation));
                    icon=QString("<img src=\"%1\" style=\"vertical-align:middle\"> ").arg(url.toString());
                }
                html+=QString("<p style=\"margin:6px 0\">%1<a href=\"lookup:%2\" style=\"color:#9fe0c0\"><b>%3</b></a>"
                    "<br>&nbsp;&nbsp;&nbsp;%4").arg(icon).arg(type).arg(name,r.value("ingredients").toString().toHtmlEscaped());
                if(!r.value("requires").toString().isEmpty())
                    html+="<br>&nbsp;&nbsp;&nbsp;<span style=\"color:#a0a8b0\">"+r.value("requires").toString().toHtmlEscaped()+"</span>";
                html+="</p>";
            }
            return html;
        };
        const auto makes=obj.value("makes").toArray(), uses=obj.value("uses").toArray();
        QString html="<p>"+detailText->property("itemHeading").toString().toHtmlEscaped()+"</p>";
        html+=makes.isEmpty() ? "<p>Not crafted from a recipe.</p>" : "<h3>Made by</h3>"+rows(makes);
        html+=uses.isEmpty() ? "<p>Not used in any recipe.</p>" : "<h3>Used in</h3>"+rows(uses);
        if(obj.value("truncated").toBool()) html+="<p>(list shortened)</p>";
        detailText->setHtml(html);
        detailText->verticalScrollBar()->setValue(0);
    }
    void followDetailLink(const QUrl &url) {
        if(url.scheme()!="lookup") return;
        const int type=url.path().toInt();
        if(type<=0) return;
        setLookup(type,lookupNames.value(type,"Item"));
        lookupRecipes();
    }
    void itemAction(const QString &action) {
        if(actionSlot<0) return;
        sendInventoryRequest({{"kind","item_action"},{"action",action},{"slot",actionSlot},{"type",actionType}});
        detailsPage->hide();
    }
    // Plain text would otherwise inherit the link format left at the cursor by a
    // previous page with links, underlining the whole page.
    void setDetailText(const QString &text) {
        detailText->clear();
        detailText->setCurrentCharFormat(QTextCharFormat());
        detailText->setPlainText(text);
    }
    // Opens the shared details overlay with a placeholder until the bridge answers.
    int openDetails(const QString &heading, const QString &loading) {
        if(!detailsPage) {
            detailsPage=new QWidget(this);
            detailsPage->setObjectName("detailsPage");
            detailsPage->installEventFilter(this);
            auto *layout=new QVBoxLayout(detailsPage);
            detailText=new QTextBrowser;
            detailText->setOpenLinks(false);
            connect(detailText,&QTextBrowser::anchorClicked,this,[this](const QUrl &url){followDetailLink(url);});
            QScroller::grabGesture(detailText->viewport(),QScroller::TouchGesture);
            layout->addWidget(detailText,1);
            itemActionRow=new QWidget;
            auto *actions=new QHBoxLayout(itemActionRow);
            actions->setContentsMargins(0,0,0,0);
            favoriteButton=new QPushButton("Favourite"); splitButton=new QPushButton("Split");
            dropButton=new QPushButton("Drop"); useButton=new QPushButton("Use");
            for(auto *button:{useButton,favoriteButton,splitButton,dropButton}) {
                button->setMinimumHeight(36); actions->addWidget(button);
            }
            connect(favoriteButton,&QPushButton::clicked,this,[this]{itemAction("favorite");});
            connect(splitButton,&QPushButton::clicked,this,[this]{itemAction("split");});
            connect(useButton,&QPushButton::clicked,this,[this]{itemAction("use");});
            // Dropping throws the item into the world, so it needs a second tap.
            connect(dropButton,&QPushButton::clicked,this,[this]{
                if(dropArmed) { dropArmed=false; itemAction("drop"); return; }
                dropArmed=true; updateItemActionRow();
                const int armedSlot=actionSlot;
                QTimer::singleShot(3000,this,[this,armedSlot]{
                    if(dropArmed && actionSlot==armedSlot) { dropArmed=false; updateItemActionRow(); }
                });
            });
            layout->addWidget(itemActionRow);
            auto *bottom=new QHBoxLayout;
            lookupButton=new QPushButton("Recipes");
            lookupButton->setMinimumHeight(36); lookupButton->hide();
            connect(lookupButton,&QPushButton::clicked,this,[this]{lookupRecipes();});
            auto *close=new QPushButton("Back to slots");
            close->setMinimumHeight(36);
            bottom->addWidget(lookupButton); bottom->addWidget(close,1);
            layout->addLayout(bottom);
            connect(close,&QPushButton::clicked,detailsPage,&QWidget::hide);
        }
        setDetailText(heading+"\n\n"+loading);
        actionSlot=-1; actionUse.clear(); dropArmed=false; updateItemActionRow();
        lookupType=0; lookupName.clear(); lookupButton->hide();
        detailsPage->setGeometry(rect());
        detailsPage->raise();
        detailsPage->show();
        detailText->setProperty("itemHeading",heading);
        detailText->setProperty("waiting",true);
        const int id=++inspectionRequest;
        QTimer::singleShot(1500,this,[this,id]{
            if(inspectionRequest==id && detailsPage->isVisible() && detailText->property("waiting").toBool())
                setDetailText(detailText->property("itemHeading").toString()+"\n\nDetails unavailable. Tap Back to try again.");
        });
        return id;
    }
    void inspect(const QString &container,const QJsonObject &item,const QString &slot) {
        if(!gamePort) return;
        const QString name=item.value("name").toString();
        const int id=openDetails(name+"\n"+slot+(item.value("stack").toInt()>0 ? QString(" · ×%1").arg(item.value("stack").toInt()) : QString()),"Loading item details…");
        auto request=QJsonObject{{"version",1},{"kind","item_inspect"},{"token",token},
            {"requestId",id},{"container",container},{"slot",item.value("slot")},
            {"type",item.value("type")},{"name",name}};
        socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
        setLookup(item.value("type").toInt(),name);
        if(container=="inventory") {
            actionSlot=item.value("slot").toInt(-1); actionType=item.value("type").toInt();
            actionStack=item.value("stack").toInt(); actionFavorite=item.value("favorite").toBool();
            updateItemActionRow();
        }
    }
    void inspectRecipe() {
        auto *row=recipeList->currentItem();
        if(!gamePort || !row) return;
        const int id=openDetails(row->text(),"Loading recipe…");
        setLookup(row->data(Qt::UserRole+1).toInt(),row->data(Qt::UserRole+3).toString());
        auto request=QJsonObject{{"version",1},{"kind","recipe_details"},{"token",token},{"requestId",id},
            {"recipe",row->data(Qt::UserRole).toInt()},{"type",row->data(Qt::UserRole+1).toInt()}};
        socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
    }
    void showRecipeDetails(const QJsonObject &obj) {
        if(!detailsPage || !detailsPage->isVisible() || obj.value("requestId").toInt()!=inspectionRequest) return;
        detailText->setProperty("waiting",false);
        if(obj.value("changed").toBool()) {
            setDetailText(detailText->property("itemHeading").toString()+"\n\nThis recipe list changed. Go back and select it again.");
            return;
        }
        QString heading=obj.value("name").toString();
        if(obj.value("stack").toInt()>1) heading+=QString(" ×%1").arg(obj.value("stack").toInt());
        QStringList sections{heading};
        QStringList ingredients{"Ingredients"};
        for(const auto v:obj.value("ingredients").toArray()) {
            const auto i=v.toObject();
            const int have=i.value("have").toInt(-1);
            ingredients.append(QString("• %1 ×%2").arg(i.value("name").toString()).arg(i.value("stack").toInt())
                + (have>=0 ? QString("  (have %1)").arg(have) : QString()));
        }
        sections.append(ingredients.join('\n'));
        if(!obj.value("requires").toString().isEmpty()) sections.append(obj.value("requires").toString());
        QStringList lines;
        for(const auto line:obj.value("lines").toArray()) lines.append(line.toString());
        if(!lines.isEmpty()) sections.append(lines.join('\n'));
        setDetailText(sections.join("\n\n"));
        detailText->verticalScrollBar()->setValue(0);
    }
    QLineEdit *recipeSearch=nullptr;
    QPushButton *craftKeys=nullptr;
    // Search filters the received list locally; the game is not asked again.
    void filterRecipes() {
        const QString needle=recipeSearch->text().trimmed();
        for(int i=0; i<recipeList->count(); ++i) {
            auto *row=recipeList->item(i);
            row->setHidden(!needle.isEmpty() && !row->data(Qt::UserRole+3).toString().contains(needle,Qt::CaseInsensitive));
        }
        if(recipeList->currentItem() && recipeList->currentItem()->isHidden()) recipeList->setCurrentItem(nullptr);
        updateCraftButtons();
    }
    void showItemDetails(const QJsonObject &obj) {
        if(!detailsPage || !detailsPage->isVisible() || obj.value("requestId").toInt()!=inspectionRequest) return;
        detailText->setProperty("waiting",false);
        QStringList sections{detailText->property("itemHeading").toString()};
        if(obj.value("changed").toBool()) {
            sections.append("The item in this slot changed. Go back and select it again.");
            actionSlot=-1; updateItemActionRow();
        } else {
            actionUse=itemActions.contains("use") ? obj.value("useKind").toString() : QString();
            updateItemActionRow();
            QStringList stats;
            const auto add=[&](const char *key,const QString &label) {
                if(const int value=obj.value(key).toInt(); value>0) stats.append(label.arg(value));
            };
            add("damage","%1 base damage"); add("defense","%1 defense"); add("mana","%1 mana cost");
            add("healLife","Restores %1 life"); add("healMana","Restores %1 mana");
            add("pick","%1% pickaxe power"); add("axe","%1% axe power"); add("hammer","%1% hammer power");
            if(obj.value("accessory").toBool()) stats.append("Accessory");
            if(obj.value("material").toBool()) stats.append("Material");
            if(obj.value("consumable").toBool()) stats.append("Consumable");
            if(!stats.isEmpty()) sections.append(stats.join('\n'));
            QStringList description;
            for(const auto line:obj.value("lines").toArray()) description.append(line.toString());
            if(!description.isEmpty()) sections.append(description.join('\n'));
            // Reforge changes, green when better and red when worse, as in the game.
            QStringList reforge;
            for(const auto value:obj.value("prefix").toArray()) {
                const auto line=value.toObject();
                reforge.append(QString("<span style=\"color:%1\">%2</span>")
                    .arg(line.value("good").toBool() ? "#78be78" : "#e07a7a",line.value("text").toString().toHtmlEscaped()));
            }
            if(sections.size()==1 && reforge.isEmpty()) sections.append("No additional item details.");
            QStringList html;
            for(const auto &section:sections) html.append(section.toHtmlEscaped().replace('\n',"<br>"));
            // After the heading and the stats, before the description.
            if(!reforge.isEmpty()) html.insert(qMin(stats.isEmpty() ? 1 : 2,int(html.size())),reforge.join("<br>"));
            detailText->clear();
            detailText->setCurrentCharFormat(QTextCharFormat());
            detailText->setHtml("<p>"+html.join("</p><p>")+"</p>");
            detailText->verticalScrollBar()->setValue(0);
            return;
        }
        setDetailText(sections.join("\n\n"));
        detailText->verticalScrollBar()->setValue(0);
    }
    int hotbarRequest=0, moveRequest=0;
    bool awaitingHotbar=false, awaitingMove=false;
    QString actionFeedback;
    QElapsedTimer actionFeedbackAge;
    // Inventory changes share one request slot; the bridge answers each with inventory_result.
    void sendInventoryRequest(QJsonObject request) {
        if(!gamePort || awaitingMove) return;
        const int id=++moveRequest;
        request.insert("version",1); request.insert("token",token); request.insert("requestId",id);
        socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
        awaitingMove=true;
        QTimer::singleShot(1000,this,[this,id]{
            if(id!=moveRequest || !awaitingMove) return;
            awaitingMove=false;
            actionFeedback="Terraria did not confirm the change";
            actionFeedbackAge.restart();
        });
    }
    void moveItem(int from, int to, int fromType, int toType) {
        sendInventoryRequest({{"kind","inventory_move"},{"from",from},{"to",to},{"fromType",fromType},{"toType",toType}});
    }
    void trashItem(int slot, int type, int trashType) {
        sendInventoryRequest({{"kind","inventory_trash"},{"slot",slot},{"type",type},{"trashType",trashType}});
    }
    void chestRequest(const QString &kind, QJsonObject request) {
        request.insert("kind",kind); request.insert("chest",openChest);
        sendInventoryRequest(request);
    }
    void equipItem(const QString &container, int slot, int type) {
        QJsonObject request{{"kind",container=="inventory" ? "inventory_equip" : "equipment_unequip"},{"slot",slot},{"type",type}};
        if(container!="inventory") request.insert("container",container);
        sendInventoryRequest(request);
    }
    void moveResult(const QJsonObject &obj) {
        if(!awaitingMove || obj.value("requestId").toInt()!=moveRequest) return;
        awaitingMove=false;
        if(obj.value("action").toString()=="craft") requestRecipes();
        if(obj.value("action").toString()=="banner") requestBanners();
        if(obj.value("action").toString()=="chat" && obj.value("ok").toBool()) { chatInput->clear(); requestChat(); }
        const QString reason=obj.value("reason").toString(), action=obj.value("action").toString();
        actionFeedback=obj.value("ok").toBool() ? (action=="equip" ? "Equipped" : action=="unequip" ? "Moved to inventory"
                : action=="trash" ? "Moved to trash" : action=="take" ? "Moved to inventory"
                : action=="store" ? "Stored in "+containerName(openChest,chestName)
                : action=="loot" ? "Looted all" : action=="deposit" ? "Deposited all"
                : action=="stack" ? "Quick stacked" : action=="restock" ? "Restocked"
                : action=="sort" || action=="chest_sort" ? "Sorted" : action=="stack_nearby" ? "Stacked into nearby chests" : action=="favorite" ? "Favourite changed"
                : action=="visibility" ? "Visibility changed" : action=="pet" ? "Pet toggled" : action=="light" ? "Light pet toggled"
                : action=="loadout" ? "Loadout switched" : action=="buff" ? "Buff ended" : action=="banner" ? "Banner claimed"
                : action=="split" ? "Stack split" : action=="drop" ? "Dropped" : action=="use" ? "Done"
                : action=="talk" ? "Done" : action=="buy" ? "Bought" : action=="sell" ? "Sold"
                : action=="chat" ? "Sent" : action=="emote" ? "Emote shown"
                : action=="craft" ? (obj.value("onCursor").toBool() ? "Crafted; no room, the item is on the cursor" : "Crafted")
                : obj.value("merged").toBool() ? "Stacks combined" : "Item moved")
            : reason=="full" ? (action=="split" ? "No empty slot for the split stack" : "No room in the inventory")
            : reason=="otherheal" ? "Quick heal would use a different potion first"
            : reason=="othermana" ? "Quick mana would use a different potion first"
            : reason=="cooldown" ? "Potion sickness: wait before drinking another"
            : reason=="fulllife" ? "Life is already full" : reason=="fullmana" ? "Mana is already full"
            : reason=="buffsfull" ? "No room for another buff"
            : reason=="maxed" ? "Terraria will not use that now (already used, or not yet unlocked)"
            : reason=="rules" && action=="use" ? "Terraria cannot use that item now"
            : reason=="rules" && action=="loadout" ? "Cannot switch loadouts right now"
            : reason=="rules" && action=="buff" ? "Terraria kept that buff"
            : reason=="single" ? "A single item cannot be split"
            : reason=="locked" ? "Terraria could not open it (a lock box needs its key)"
            : reason=="favorite" ? (action=="trash" ? "Favorited items cannot be trashed" : action=="drop" ? "Favorited items cannot be dropped" : "Favorited items stay in place")
            : reason=="money" ? "Not enough money"
            : reason=="long" ? "That message is too long"
            : reason=="rules" && action=="emote" ? "That emote is not unlocked yet"
            : reason=="far" ? "Too far away to talk"
            : reason=="closed" && (action=="talk" || action=="buy" || action=="sell") ? "The conversation has ended"
            : reason=="rules" && action=="sell" ? "The shop will not buy that"
            : reason=="closed" ? "The container is closed"
            : reason=="missing" ? "Missing materials or crafting station"
            : reason=="chestfull" ? "The container is full"
            : reason=="rules" && action=="equip" ? "Terraria could not equip that item"
            : reason=="busy" ? "Busy: finish using the item and empty the cursor"
            : reason=="changed" ? "Inventory changed; try again"
            : reason=="rules" ? "That slot does not accept this item"
            : "Terraria refused the move";
        actionFeedbackAge.restart();
    }
    void selectHotbar(int slot) {
        if(!gamePort || awaitingHotbar) return;
        const int id=++hotbarRequest;
        auto request=QJsonObject{{"version",1},{"kind","hotbar_select"},{"token",token},
            {"requestId",id},{"slot",slot}};
        socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
        awaitingHotbar=true;
        QTimer::singleShot(1000,this,[this,id]{
            if(id!=hotbarRequest || !awaitingHotbar) return;
            awaitingHotbar=false;
            actionFeedback="Terraria did not confirm the selection";
            actionFeedbackAge.restart();
        });
    }
    void hotbarResult(const QJsonObject &obj) {
        if(!awaitingHotbar || obj.value("requestId").toInt()!=hotbarRequest) return;
        awaitingHotbar=false;
        actionFeedback=obj.value("allowed").toBool() && obj.value("selected")==obj.value("requested")
            ? QString("Holding hotbar slot %1").arg(obj.value("selected").toInt()+1)
            : QString("Terraria kept the current hotbar slot");
        actionFeedbackAge.restart();
    }
    void refreshItems() {
        if(inventory->isVisible()) {
            // The bridge reports the trash can separately; show it as grid slot 59.
            QJsonArray shown=inventoryData;
            for(const auto v:trashData) { auto item=v.toObject(); item["slot"]=59; shown.append(item); }
            inventory->setItems(shown,selected);
        }
        if(gear->isVisible()) gear->setItems(gearData,-1,dyeData);
        if(chestPage && chestPage->isVisible()) {
            chestGrid->setChestSize(chestSize);
            chestGrid->setItems(chestData);
        }
    }
    void refreshBuffs(const QJsonObject &obj) {
        auto details=obj.value("buffDetails").toArray();
        if(!obj.contains("buffDetails")) {
            for(auto name:obj.value("buffs").toArray())
                details.append(QJsonObject{{"name",name}});
        }
        if(details==shownBuffs) return;
        shownBuffs=details;
        // The hint label and End buff button stay as the last two entries.
        while(buffLayout->count()>2) {
            auto *item=buffLayout->takeAt(0);
            delete item->widget();
            delete item;
        }
        buffHint->setText(details.isEmpty() ? "No active buffs" : "Tap a buff");
        selectedBuff={}; endBuff->hide();
        for(auto value:details) {
            const auto buff=value.toObject();
            const auto name=buff.value("name").toString();
            const auto image=loadIcon("Buff",buff.value("type").toInt());
            auto *button=new QToolButton;
            button->setAccessibleName(name);
            button->setToolTip(name);
            button->setMinimumSize(32,32);
            if(image.isNull()) button->setText(name);
            else { button->setIcon(QPixmap::fromImage(image)); button->setIconSize(QSize(24,24)); }
            connect(button,&QToolButton::clicked,buffHint,[this,name,buff]{
                buffHint->setText(name); selectedBuff=buff;
                endBuff->setVisible(buff.value("removable").toBool() && gear->equipControlEnabled());
            });
            buffLayout->insertWidget(buffLayout->count()-2,button);
        }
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
        // Before the map is opened, a heartbeat tells the bridge the panel is running.
        if(payload.isEmpty()) payload=QJsonObject{{"kind","panel_alive"}};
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
        const QString nextWorld=obj.value("worldId").toString();
        if(nextWorld!=worldKey) loadWaypoints(nextWorld);
        updateMarkButtons();
        const bool hotbarControl=obj.value("hotbarControl").toBool();
        const bool inventoryControl=obj.value("inventoryControl").toBool();
        inventory->setHotbarControl(hotbarControl);
        inventory->setInventoryControl(inventoryControl);
        const bool equipControl=obj.value("equipControl").toBool();
        inventory->setEquipControl(equipControl); gear->setEquipControl(equipControl);
        inventory->setTrashControl(obj.value("trashControl").toBool());
        QSet<QString> actions;
        for(const auto value:obj.value("itemActions").toArray()) actions.insert(value.toString());
        if(actions!=itemActions) {
            itemActions=actions;
            inventory->setItemActions(actions);
            inventory->setSortControl(actions.contains("sort"));
            chestSort->setVisible(actions.contains("chest_sort"));
            updateItemActionRow();
        }
        const bool showFeedback=actionFeedbackAge.isValid() && actionFeedbackAge.elapsed()<2000;
        QStringList controls;
        if(hotbarControl) controls<<"hotbar";
        if(inventoryControl) controls<<"inventory";
        status->setText(obj.value("dead").toBool() ? "Respawning" : showFeedback ? actionFeedback :
                        controls.isEmpty() ? "Live · read-only" : "Live · "+controls.join(" + ")+" control");
        watchVitals(obj);
        if(backdropOn && obj.contains("env") && backdrop.set(obj.value("env").toObject())) update();
        if(!onMapTab) {
            stats->setText("Defense  " + QString::number(obj.value("defense").toInt()));
            setBar(hp, obj, "health", "maxHealth", "HP");
            setBar(mana, obj, "mana", "maxMana", "Mana");
            hearts->setValues(obj.value("health").toInt(),obj.value("maxHealth").toInt(),
                              obj.value("mana").toInt(),obj.value("maxMana").toInt());
            refreshInfo(obj.value("info").toArray());
        }
        pauseAvailable=obj.value("pauseControl").toBool();
        pauseButton->setVisible(!onMapTab && pauseAvailable);
        pauseButton->setText(obj.value("paused").toBool() ? "Resume" : "Pause");
        // Partial packets retain the last complete inventory; a full refresh is
        // repeated by the bridge to recover from dropped localhost packets.
        if(obj.contains("inventory")) inventoryData=obj.value("inventory").toArray();
        if(obj.contains("equipment")) gearData=obj.value("equipment").toArray();
        if(obj.contains("dyes")) dyeData=obj.value("dyes").toArray();
        if(obj.contains("trash")) trashData=obj.value("trash").toArray();
        updateEquipmentExtras(obj);
        updateTown(obj);
        updateChat(obj);
        const bool chestControl=obj.value("chestControl").toBool();
        setOpenChest(chestControl ? obj.value("chestId").toInt(-1) : -1);
        chestGrid->setStoreControl(chestControl && openChest!=-1);
        const bool canBanner=obj.value("bannerControl").toBool();
        bannersButton->setVisible(canBanner);
        if(!canBanner && bannersButton->isChecked()) bannersButton->setChecked(false);
        const bool canCraft=obj.value("craftControl").toBool();
        if(canCraft!=craftControl) {
            craftControl=canCraft;
            tabs->setTabVisible(tabs->indexOf(craftPage),canCraft);
            if(lookupButton && detailsPage && !detailsPage->isVisible()) lookupButton->setVisible(false);
            updateCraftButtons();
        }
        if(openChest!=-1 && obj.contains("chest")) {
            chestData=obj.value("chest").toArray();
            chestSize=obj.value("chestSize").toInt();
            chestName=obj.value("chestName").toString();
            chestTitle->setText(containerName(openChest,chestName));
        }
        const int nextSelected=obj.value("selected").toInt(-1);
        if(nextSelected!=selected || obj.contains("inventory") || obj.contains("equipment") || obj.contains("dyes") || obj.contains("trash") || obj.contains("chest")) {
            selected=nextSelected;
            refreshItems();
        }
        if(!location->isVisible()) return;
        QString where;
        if(obj.contains("tileX")) where=QString("Tile %1, %2").arg(obj.value("tileX").toInt()).arg(obj.value("tileY").toInt());
        if(obj.contains("clockMinutes")) {
            int m=obj.value("clockMinutes").toInt();
            where+=QString(" • %1:%2").arg(m/60,2,10,QChar('0')).arg(m%60,2,10,QChar('0'));
        }
        location->setText(where);
        refreshBuffs(obj);
    }
    // Town NPCs: the People list with housing, nearby NPCs, conversations and shops.
    QWidget *peoplePage=nullptr, *nearbyPage=nullptr, *nearbyPick=nullptr, *talkView=nullptr, *shopView=nullptr;
    QListWidget *peopleList=nullptr, *nearbyList=nullptr, *shopList=nullptr;
    QLabel *housingResult=nullptr, *talkName=nullptr, *talkText=nullptr, *shopMoney=nullptr;
    QScrollArea *talkScroll=nullptr;
    QPushButton *checkRoom=nullptr, *moveIn=nullptr, *moveOut=nullptr, *talkButton=nullptr, *buyOne=nullptr, *shopDetails=nullptr;
    QGridLayout *talkButtons=nullptr;
    QTimer peopleRefresh;
    int peopleRequest=0, housingRequest=0, talkingTo=-1, shopIndex=0;
    bool townControl=false;
    QPoint playerTile;
    QJsonArray shownPeople, shownNearby, shownTalkButtons, shownShop;
    // Chat text carries the game's colour and item tags; the panel shows the words only.
    static QString plainChat(QString text) {
        static const QRegularExpression colour(R"(\[c/[0-9A-Fa-f]+:([^\]]*)\])");
        static const QRegularExpression tag(R"(\[[a-z](?:/[^:\]]*)?:[^\]]*\])");
        text.replace(colour,"\\1");
        text.remove(tag);
        return text.trimmed();
    }
    static QString coinText(qint64 copper) {
        if(copper<=0) return "free";
        QStringList parts;
        const std::pair<qint64,const char*> coins[]{{1000000,"platinum"},{10000,"gold"},{100,"silver"},{1,"copper"}};
        for(const auto &[value,name]:coins) if(copper>=value) { parts<<QString("%1 %2").arg(copper/value).arg(name); copper%=value; }
        return parts.join(" ");
    }
    QIcon headIcon(int head) {
        if(head<=0 || !map->headIcon) return {};
        const QImage image=map->headIcon(false,head);
        return image.isNull() ? QIcon() : QIcon(QPixmap::fromImage(image));
    }
    void updateStoreMode() {
        inventory->setStoreControl(openChest!=-1 || shopIndex>0);
        inventory->setStoreText(shopIndex>0 && openChest==-1 ? "Sell" : "Store");
    }
    // Tabs accept dragged items: Equipment equips, Chest stores into the open chest,
    // Nearby sells to the open shop, Inventory unequips or takes.
    QString dropTabAt(QPointF global) const {
        auto *bar=tabs->tabBar();
        const QPoint at=bar->mapFromGlobal(global.toPoint());
        if(!bar->rect().contains(at)) return {};
        const QString name=bar->tabText(bar->tabAt(at));
        if(name=="Inventory") return "inventory";
        if(name=="Equipment") return "equipment";
        if(name=="Chest" && openChest!=-1) return "chest";
        if(name=="Nearby" && shopIndex>0 && openChest==-1) return "sell";
        return {};
    }
    void highlightDropTab(const QString &tab) {
        auto *bar=tabs->tabBar();
        const QHash<QString,QString> names{{"inventory","Inventory"},{"equipment","Equipment"},{"chest","Chest"},{"sell","Nearby"}};
        for(int i=0;i<bar->count();++i)
            bar->setTabTextColor(i,!tab.isEmpty() && bar->tabText(i)==names.value(tab) ? QColor("#6fd3ff") : QColor());
    }
    // The controller's inventory button while the HUD is hidden: the next visible tab, in a loop.
    void cycleTab() {
        if(detailsPage && detailsPage->isVisible()) detailsPage->hide();
        const int count=tabs->count();
        for(int step=1; step<=count; ++step) {
            const int index=(tabs->currentIndex()+step)%count;
            if(tabs->isTabVisible(index) && tabs->isTabEnabled(index)) { tabs->setCurrentIndex(index); return; }
        }
    }
    void storeOrSell(int slot, int type) {
        if(shopIndex>0 && openChest==-1) sendInventoryRequest({{"kind","shop_sell"},{"slot",slot},{"type",type}});
        else chestRequest("chest_store",{{"slot",slot},{"type",type}});
    }
    void sendTownRequest(QJsonObject request, int &counter) {
        if(!gamePort) return;
        request.insert("version",1); request.insert("token",token); request.insert("requestId",++counter);
        socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
    }
    void requestPeople() {
        if(townControl && peopleView->isVisible()) sendTownRequest({{"kind","people_list"}},peopleRequest);
    }
    void showPeople(const QJsonObject &obj) {
        if(obj.value("requestId").toInt()!=peopleRequest) return;
        const auto people=obj.value("people").toArray();
        if(people==shownPeople) return;
        shownPeople=people;
        const int keep=peopleList->currentItem() ? peopleList->currentItem()->data(Qt::UserRole).toInt() : -1;
        const QSignalBlocker quiet(peopleList);
        peopleList->clear();
        for(const auto value:people) {
            const auto npc=value.toObject();
            QString line=npc.value("name").toString();
            if(npc.value("role").toString()!=line) line+="  ·  "+npc.value("role").toString();
            line+="\n"+QString(npc.value("wanders").toBool() ? "Travels, never takes a house"
                : npc.value("homeless").toBool() ? "Homeless"
                : "Home "+MapView::directionText(QPoint(npc.value("homeX").toInt(),npc.value("homeY").toInt())-playerTile));
            auto *row=new QListWidgetItem(headIcon(npc.value("head").toInt()),line);
            row->setData(Qt::UserRole,npc.value("npc").toInt());
            row->setData(Qt::UserRole+1,npc);
            if(npc.value("homeless").toBool() && !npc.value("wanders").toBool()) row->setForeground(QColor("#f3de87"));
            peopleList->addItem(row);
            if(npc.value("npc").toInt()==keep) peopleList->setCurrentItem(row);
        }
        if(people.isEmpty()) housingResult->setText("No town NPCs live in this world yet. Build a house to attract one.");
        updatePeopleButtons();
    }
    void updatePeopleButtons() {
        const auto npc=peopleList->currentItem() ? peopleList->currentItem()->data(Qt::UserRole+1).toJsonObject() : QJsonObject();
        checkRoom->setEnabled(townControl);
        moveIn->setEnabled(townControl && !npc.isEmpty() && !npc.value("wanders").toBool());
        moveOut->setEnabled(townControl && !npc.isEmpty() && !npc.value("homeless").toBool() && !npc.value("wanders").toBool());
    }
    void housing(const QString &action) {
        QJsonObject request{{"kind","housing"},{"action",action}};
        if(action!="check") {
            const auto npc=peopleList->currentItem() ? peopleList->currentItem()->data(Qt::UserRole+1).toJsonObject() : QJsonObject();
            if(npc.isEmpty()) return;
            request.insert("npc",npc.value("npc")); request.insert("type",npc.value("type"));
            housingResult->setProperty("npcName",npc.value("name").toString());
        }
        housingResult->setText(action=="check" ? "Checking the room you are standing in…" : "Asking Terraria…");
        sendTownRequest(request,housingRequest);
    }
    void showHousing(const QJsonObject &obj) {
        if(obj.value("requestId").toInt()!=housingRequest) return;
        const QString action=obj.value("action").toString(), name=housingResult->property("npcName").toString();
        QStringList lines;
        for(const auto value:obj.value("lines").toArray()) { const QString line=plainChat(value.toString()); if(!line.isEmpty()) lines<<line; }
        QString text;
        if(action=="check") text=lines.isEmpty() ? "Terraria gave no answer for this spot." : lines.join("\n");
        else if(obj.value("ok").toBool()) text=action=="move" ? name+" moved in here." : name+" moved out and is now homeless.";
        else if(obj.value("reason").toString()=="changed") text="That NPC is gone or changed. Pick them again.";
        else text=(action=="move" ? name+" cannot move in here." : name+" could not move out.")+(lines.isEmpty() ? "" : "\n"+lines.join("\n"));
        housingResult->setText(text);
        requestPeople();
    }
    void talk(const QString &action, QJsonObject request={}) {
        request.insert("kind","talk"); request.insert("action",action);
        sendInventoryRequest(request);
    }
    void updateTown(const QJsonObject &obj) {
        if(obj.contains("tileX")) playerTile=QPoint(obj.value("tileX").toInt(),obj.value("tileY").toInt());
        const bool control=obj.value("townControl").toBool();
        const bool bestiary=obj.value("bestiaryControl").toBool();
        if(control!=townControl || bestiary!=bestiaryControl) {
            townControl=control; bestiaryControl=bestiary;
            tabs->setTabVisible(tabs->indexOf(peoplePage),control || bestiary);
            if(!control) shownPeople={};
            bestiaryToggle->setVisible(bestiary && control);
            // Without town control the tab holds only the bestiary.
            if(bestiary && !control && !bestiaryToggle->isChecked()) bestiaryToggle->setChecked(true);
            if(!bestiary && bestiaryToggle->isChecked()) bestiaryToggle->setChecked(false);
            updatePeopleButtons();
        }
        const auto nearby=obj.value("nearby").toArray();
        const auto conversation=obj.value("talk").toObject();
        const int talker=conversation.isEmpty() ? -1 : conversation.value("npc").toInt();
        const int index=tabs->indexOf(nearbyPage);
        const bool wasVisible=tabs->isTabVisible(index);
        tabs->setTabVisible(index,control && (!nearby.isEmpty() || talker>=0));
        if(!tabs->isTabVisible(index) && wasVisible && tabs->currentWidget()==nearbyPage) tabs->setCurrentWidget(inventoryPage);
        // A conversation started in the game brings its tab forward, as a chest does.
        if(talker>=0 && talker!=talkingTo) tabs->setCurrentWidget(nearbyPage);
        talkingTo=talker;
        if(nearby!=shownNearby) {
            shownNearby=nearby;
            const int keep=nearbyList->currentItem() ? nearbyList->currentItem()->data(Qt::UserRole).toInt() : -1;
            const QSignalBlocker quiet(nearbyList);
            nearbyList->clear();
            for(const auto value:nearby) {
                const auto npc=value.toObject();
                QString line=npc.value("name").toString();
                if(npc.value("role").toString()!=line) line+="  ·  "+npc.value("role").toString();
                auto *row=new QListWidgetItem(headIcon(npc.value("head").toInt()),line);
                row->setData(Qt::UserRole,npc.value("npc").toInt());
                row->setData(Qt::UserRole+1,npc.value("type").toInt());
                nearbyList->addItem(row);
                if(npc.value("npc").toInt()==keep) nearbyList->setCurrentItem(row);
            }
            if(!nearbyList->currentItem() && nearbyList->count()==1) nearbyList->setCurrentRow(0);
            talkButton->setEnabled(nearbyList->currentItem()!=nullptr);
        }
        nearbyPick->setVisible(talker<0);
        talkView->setVisible(talker>=0);
        const int shop=talker>=0 ? conversation.value("shop").toInt() : 0;
        if(shop!=shopIndex) { shopIndex=shop; updateStoreMode(); }
        if(talker<0) { shownTalkButtons={}; shownShop={}; return; }
        QString title=conversation.value("name").toString();
        if(conversation.value("role").toString()!=title) title+="  ·  "+conversation.value("role").toString();
        talkName->setText(title);
        const QString words=plainChat(conversation.value("text").toString());
        talkText->setText(words);
        talkScroll->setVisible(!words.isEmpty());
        const auto buttons=conversation.value("buttons").toArray();
        if(buttons!=shownTalkButtons) {
            shownTalkButtons=buttons;
            while(auto *item=talkButtons->takeAt(0)) { delete item->widget(); delete item; }
            int n=0;
            for(const auto value:buttons) {
                const auto b=value.toObject();
                QString label=plainChat(b.value("text").toString());
                if(b.value("coins").toInt()>0) label+=" ("+coinText(b.value("coins").toInt())+")";
                auto *button=new QPushButton(label);
                button->setMinimumHeight(36);
                const int id=b.value("id").toInt(); const QString text=b.value("text").toString();
                connect(button,&QPushButton::clicked,this,[this,id,text]{talk("button",{{"button",id},{"text",text}});});
                talkButtons->addWidget(button,n/3,n%3);
                ++n;
            }
            // The Guide's lookup, as in the Android companion: any item, by name.
            if(conversation.value("type").toInt()==22 && craftControl && craftKeys) {
                auto *button=new QPushButton("Recipe lookup");
                button->setMinimumHeight(36);
                connect(button,&QPushButton::clicked,this,[this]{
                    if(bannersButton) bannersButton->setChecked(false);
                    tabs->setCurrentWidget(craftPage);
                    craftKeys->setChecked(true);
                    actionFeedback="Type an item's name, then Look up"; actionFeedbackAge.restart();
                });
                talkButtons->addWidget(button,n/3,n%3);
            }
        }
        shopView->setVisible(shop>0);
        if(shop<=0) { shownShop={}; return; }
        const auto store=obj.value("shop").toObject();
        const qint64 money=store.value("money").toVariant().toLongLong();
        shopMoney->setText(money>=0 ? "Your money: "+coinText(money)+"  ·  To sell, pick an item in Inventory and tap Sell" : "");
        const auto items=store.value("items").toArray();
        if(items==shownShop) return;
        shownShop=items;
        const int keep=shopList->currentItem() ? shopList->currentItem()->data(Qt::UserRole).toInt() : -1;
        const int scroll=shopList->verticalScrollBar()->value();
        // Clearing would briefly drop the selection and release a held Buy 1.
        const QSignalBlocker quiet(shopList);
        shopList->clear();
        for(const auto value:items) {
            const auto item=value.toObject();
            QString line=item.value("name").toString();
            if(item.value("stack").toInt()>1) line+=QString(" (%1 left)").arg(item.value("stack").toInt());
            line+="  ·  "+(item.value("currency").toInt()!=-1 && !item.value("priceText").toString().isEmpty()
                ? plainChat(item.value("priceText").toString()) : coinText(item.value("price").toVariant().toLongLong()));
            QIcon icon;
            const QImage sprite=loadIcon("Item",item.value("type").toInt());
            if(!sprite.isNull()) {
                const int frames=qBound(1,item.value("frames").toInt(1),sprite.height());
                icon=QIcon(QPixmap::fromImage(sprite.copy(0,0,sprite.width(),sprite.height()/frames)));
            }
            auto *row=new QListWidgetItem(icon,line);
            row->setData(Qt::UserRole,item.value("slot").toInt());
            row->setData(Qt::UserRole+1,item.value("type").toInt());
            row->setData(Qt::UserRole+2,item);
            row->setForeground(ItemGrid::rarityColor(item.value("rare").toInt()));
            shopList->addItem(row);
            if(item.value("slot").toInt()==keep) shopList->setCurrentItem(row);
        }
        shopList->verticalScrollBar()->setValue(scroll);
        buyOne->setEnabled(shopList->currentItem()!=nullptr);
        shopDetails->setEnabled(shopList->currentItem()!=nullptr);
    }
    void resetTown() {
        townControl=false; bestiaryControl=false; talkingTo=-1; shopIndex=0; updateStoreMode();
        bestiaryToggle->setChecked(false); bestiaryToggle->hide();
        portraitQueue.clear(); portraitLoader.stop(); bestiaryGrid->clear(); bestiaryRows={}; pendingBestiary={};
        tabs->setTabVisible(tabs->indexOf(peoplePage),false); tabs->setTabVisible(tabs->indexOf(nearbyPage),false);
        peopleList->clear(); nearbyList->clear(); shopList->clear();
        shownPeople={}; shownNearby={}; shownTalkButtons={}; shownShop={};
        while(auto *item=talkButtons->takeAt(0)) { delete item->widget(); delete item; }
        housingResult->clear();
    }
    // Chat: the game's chat log, an on-screen keyboard for sending, and emotes.
    QWidget *chatPage=nullptr, *chatKeys=nullptr, *emoteView=nullptr;
    QTextBrowser *chatLog=nullptr;
    QLineEdit *chatInput=nullptr;
    QPushButton *emoteToggle=nullptr, *shiftKey=nullptr;
    QList<QPushButton*> letterKeys;
    QGridLayout *emoteGrid=nullptr;
    QTimer chatRefresh;
    int chatRequest=0, emoteRequest=0;
    bool chatControl=false, emoteControl=false, shifted=false;
    QJsonArray shownChat, shownEmotes;
    QImage emoteSheet;
    void requestChat() {
        if(chatControl && chatPage->isVisible()) sendTownRequest({{"kind","chat_log"}},chatRequest);
    }
    void showChat(const QJsonObject &obj) {
        if(obj.value("requestId").toInt()!=chatRequest) return;
        const auto lines=obj.value("lines").toArray();
        if(lines==shownChat) return;
        shownChat=lines;
        auto *bar=chatLog->verticalScrollBar();
        const bool atBottom=bar->value()>=bar->maximum()-4;
        QString html;
        for(const auto line:lines) {
            html+="<p style=\"margin:2px 0\">";
            for(const auto run:line.toArray()) {
                const auto r=run.toObject();
                const QColor colour(r.value("color").toString());
                html+=QString("<span style=\"color:%1\">%2</span>").arg(colour.isValid() ? colour.name() : "#edf1f3",r.value("text").toString().toHtmlEscaped());
            }
            html+="</p>";
        }
        if(lines.isEmpty()) html="<p style=\"color:#a7bac1\">No chat messages yet.</p>";
        chatLog->setHtml(html);
        if(atBottom) bar->setValue(bar->maximum());
    }
    void sendChat() {
        const QString text=chatInput->text().trimmed();
        if(text.isEmpty()) return;
        sendInventoryRequest({{"kind","chat_send"},{"text",text}});
    }
    void typeKey(const QString &key) {
        if(chatInput->text().size()>=200) return;
        chatInput->setText(chatInput->text()+key);
        if(shifted) { shifted=false; updateKeyLabels(); }
    }
    void updateKeyLabels() {
        shiftKey->setChecked(shifted);
        for(auto *key:letterKeys) key->setText(shifted ? key->text().toUpper() : key->text().toLower());
    }
    void requestEmotes() {
        if(emoteControl) sendTownRequest({{"kind","emote_list"}},emoteRequest);
    }
    QIcon emoteIcon(int id, int rows) {
        if(emoteSheet.isNull()) emoteSheet=readTerrariaTexture(QDir(images).filePath("Extra_48.xnb"));
        if(emoteSheet.isNull() || rows<=0) return {};
        const int w=emoteSheet.width()/8, h=emoteSheet.height()/rows;
        // Each emote has two animation frames; the first is shown, as on the game's emote menu.
        return QIcon(QPixmap::fromImage(emoteSheet.copy(id%4*2*w,(id/4+1)*h,w,h)));
    }
    void showEmotes(const QJsonObject &obj) {
        if(obj.value("requestId").toInt()!=emoteRequest) return;
        const auto groups=obj.value("groups").toArray();
        if(groups==shownEmotes) return;
        shownEmotes=groups;
        while(auto *item=emoteGrid->takeAt(0)) { delete item->widget(); delete item; }
        const int rows=obj.value("sheetRows").toInt();
        int row=0;
        for(const auto value:groups) {
            const auto group=value.toObject();
            auto *title=new QLabel(group.value("name").toString());
            title->setTextFormat(Qt::PlainText);
            emoteGrid->addWidget(title,row++,0,1,8);
            int col=0;
            for(const auto e:group.value("emotes").toArray()) {
                const auto emote=e.toObject();
                const int id=emote.value("id").toInt();
                auto *button=new QToolButton;
                button->setIcon(emoteIcon(id,rows)); button->setIconSize(QSize(34,28));
                button->setMinimumSize(44,40);
                button->setToolTip(emote.value("name").toString());
                button->setAccessibleName(emote.value("name").toString());
                connect(button,&QToolButton::clicked,this,[this,id]{sendInventoryRequest({{"kind","emote"},{"emote",id}});});
                emoteGrid->addWidget(button,row,col);
                if(++col==8) { col=0; ++row; }
            }
            if(col) ++row;
        }
    }
    void updateChat(const QJsonObject &obj) {
        const bool control=obj.value("chatControl").toBool(), emotes=obj.value("emoteControl").toBool();
        if(control==chatControl && emotes==emoteControl) return;
        chatControl=control; emoteControl=emotes;
        tabs->setTabVisible(tabs->indexOf(chatPage),control || emotes);
        emoteToggle->setVisible(emotes);
        chatKeys->setVisible(control && !emoteToggle->isChecked());
        if(!emotes) emoteToggle->setChecked(false);
    }
    void resetChat() {
        chatControl=emoteControl=false;
        tabs->setTabVisible(tabs->indexOf(chatPage),false);
        emoteToggle->setChecked(false);
        shownChat={}; shownEmotes={}; chatLog->clear(); chatInput->clear();
        while(auto *item=emoteGrid->takeAt(0)) { delete item->widget(); delete item; }
    }
    QWidget *buildChatPage() {
        chatPage=new QWidget;
        auto *layout=new QVBoxLayout(chatPage);
        layout->setContentsMargins(0,0,0,0); layout->setSpacing(4);
        chatLog=new QTextBrowser;
        chatLog->setOpenLinks(false);
        QScroller::grabGesture(chatLog->viewport(),QScroller::TouchGesture);
        layout->addWidget(chatLog,1);
        emoteView=new QScrollArea;
        auto *emoteScroll=static_cast<QScrollArea*>(emoteView);
        emoteScroll->setWidgetResizable(true); emoteScroll->setFrameShape(QFrame::NoFrame);
        auto *emoteContent=new QWidget;
        emoteGrid=new QGridLayout(emoteContent);
        emoteGrid->setContentsMargins(0,0,0,0); emoteGrid->setSpacing(2);
        emoteScroll->setWidget(emoteContent);
        QScroller::grabGesture(emoteScroll->viewport(),QScroller::TouchGesture);
        emoteView->hide();
        layout->addWidget(emoteView,2);
        auto *inputRow=new QHBoxLayout;
        // The panel never takes keyboard focus from the game, so typing uses its own keys.
        chatInput=new QLineEdit;
        chatInput->setPlaceholderText("Type a message or a command such as /roll");
        chatInput->setReadOnly(true); chatInput->setFocusPolicy(Qt::NoFocus); chatInput->setMinimumHeight(32);
        emoteToggle=new QPushButton("Emotes"); emoteToggle->setCheckable(true); emoteToggle->setMinimumHeight(32); emoteToggle->hide();
        inputRow->addWidget(chatInput,1); inputRow->addWidget(emoteToggle);
        layout->addLayout(inputRow);
        chatKeys=new QWidget;
        auto *keys=new QGridLayout(chatKeys);
        keys->setContentsMargins(0,0,0,0); keys->setSpacing(2);
        const QStringList rows{"1234567890","qwertyuiop","asdfghjkl'","zxcvbnm,.?"};
        for(int r=0; r<rows.size(); ++r) for(int c=0; c<rows[r].size(); ++c) {
            auto *key=new QPushButton(rows[r].mid(c,1));
            key->setFocusPolicy(Qt::NoFocus); key->setMinimumHeight(32);
            if(key->text().at(0).isLetter()) letterKeys<<key;
            connect(key,&QPushButton::clicked,this,[this,key]{typeKey(key->text());});
            keys->addWidget(key,r,c);
        }
        shiftKey=new QPushButton("Shift"); shiftKey->setCheckable(true);
        auto *slash=new QPushButton("/"), *bang=new QPushButton("!"), *space=new QPushButton("Space");
        auto *back=new QPushButton("⌫"), *send=new QPushButton("Send");
        int c=0;
        for(const auto &[key,span]:std::initializer_list<std::pair<QPushButton*,int>>{{shiftKey,2},{slash,1},{bang,1},{space,3},{back,1},{send,2}}) {
            key->setFocusPolicy(Qt::NoFocus); key->setMinimumHeight(32);
            keys->addWidget(key,4,c,1,span); c+=span;
        }
        connect(shiftKey,&QPushButton::clicked,this,[this]{shifted=!shifted; updateKeyLabels();});
        connect(slash,&QPushButton::clicked,this,[this]{typeKey("/");});
        connect(bang,&QPushButton::clicked,this,[this]{typeKey("!");});
        connect(space,&QPushButton::clicked,this,[this]{typeKey(" ");});
        back->setAutoRepeat(true);
        connect(back,&QPushButton::clicked,this,[this]{QString t=chatInput->text(); t.chop(1); chatInput->setText(t);});
        connect(send,&QPushButton::clicked,this,[this]{sendChat();});
        layout->addWidget(chatKeys);
        connect(emoteToggle,&QPushButton::toggled,this,[this](bool on){
            emoteView->setVisible(on); chatKeys->setVisible(!on && chatControl);
            if(on) requestEmotes();
        });
        connect(&chatRefresh,&QTimer::timeout,this,[this]{requestChat();});
        return chatPage;
    }
    // Bestiary: the game's entries with portraits, silhouettes for creatures not met yet, and details.
    QWidget *bestiaryView=nullptr, *peopleView=nullptr;
    QPushButton *bestiaryToggle=nullptr;
    QListWidget *bestiaryGrid=nullptr;
    QLabel *bestiaryInfo=nullptr;
    QButtonGroup *bestiaryFilters=nullptr;
    QLineEdit *bestiarySearch=nullptr;
    QComboBox *habitatBox=nullptr;
    QTimer portraitLoader;
    int bestiaryRequest=0, bestiaryPage=0;
    bool bestiaryControl=false;
    QJsonArray bestiaryRows, pendingBestiary;
    QHash<int,QPixmap> portraits, silhouettes;
    QList<QListWidgetItem*> portraitQueue;
    void requestBestiary(int page=0) {
        if(!bestiaryControl) return;
        if(page==0) pendingBestiary={};
        bestiaryPage=page;
        sendTownRequest({{"kind","bestiary_list"},{"page",page}},bestiaryRequest);
    }
    void showBestiary(const QJsonObject &obj) {
        if(obj.value("requestId").toInt()!=bestiaryRequest || obj.value("page").toInt()!=bestiaryPage) return;
        // Habitats come as indexes into this page's name table; keep the names.
        const auto names=obj.value("habitats").toArray();
        for(const auto value:obj.value("entries").toArray()) {
            auto row=value.toArray();
            QJsonArray places;
            for(const auto index:row.at(7).toArray()) places.append(names.at(index.toInt()).toString());
            if(row.size()>7) row[7]=places;
            pendingBestiary.append(row);
        }
        // Large lists arrive in pages that each fit one datagram.
        if(obj.value("more").toBool()) { requestBestiary(bestiaryPage+1); return; }
        bestiaryInfo->setText(QString("Found %1 of %2").arg(obj.value("known").toInt()).arg(obj.value("total").toInt()));
        if(pendingBestiary==bestiaryRows) return;
        bestiaryRows=pendingBestiary;
        // The habitat filter lists the habitats of creatures you have found.
        QSet<QString> found;
        for(const auto value:bestiaryRows) for(const auto place:value.toArray().at(7).toArray()) found.insert(place.toString());
        QStringList sorted(found.begin(),found.end());
        sorted.sort(Qt::CaseInsensitive);
        const QString keep=habitatBox->currentIndex()>0 ? habitatBox->currentText() : QString();
        {
            const QSignalBlocker quiet(habitatBox);
            habitatBox->clear();
            habitatBox->addItem("All habitats");
            habitatBox->addItems(sorted);
            const int again=keep.isEmpty() ? 0 : habitatBox->findText(keep);
            habitatBox->setCurrentIndex(again<0 ? 0 : again);
        }
        filterBestiary();
    }
    // The first animation frame of the NPC's sheet, as the bestiary portrait shows it.
    QPixmap portrait(int type, int frames, bool known) {
        auto &cache=known ? portraits : silhouettes;
        if(cache.contains(type)) return cache.value(type);
        QImage sheet=readTerrariaTexture(QDir(images).filePath(QString("NPC_%1.xnb").arg(type)));
        QPixmap result;
        if(!sheet.isNull()) {
            const int h=qMax(1,sheet.height()/qMax(1,frames));
            QImage frame=sheet.copy(0,0,sheet.width(),h).convertToFormat(QImage::Format_ARGB32_Premultiplied);
            if(!known) {
                QPainter p(&frame);
                p.setCompositionMode(QPainter::CompositionMode_SourceIn);
                p.fillRect(frame.rect(),QColor("#0d1115"));
            }
            result=QPixmap::fromImage(frame.scaled(44,44,Qt::KeepAspectRatio,frame.width()>44||frame.height()>44 ? Qt::SmoothTransformation : Qt::FastTransformation));
        }
        cache.insert(type,result);
        return result;
    }
    void filterBestiary() {
        const QString filter=bestiaryFilters->checkedButton() ? bestiaryFilters->checkedButton()->property("filter").toString() : "all";
        const int keep=bestiaryGrid->currentItem() ? bestiaryGrid->currentItem()->data(Qt::UserRole).toInt() : 0;
        const QSignalBlocker quiet(bestiaryGrid);
        portraitQueue.clear();
        bestiaryGrid->clear();
        for(const auto value:bestiaryRows) {
            const auto row=value.toArray();
            const int netId=row.at(0).toInt(), unlock=row.at(3).toInt();
            const QString category=row.at(5).toString(), name=row.at(6).toString();
            if(filter=="found" ? unlock==0 : filter!="all" && filter!=category) continue;
            // Search finds creatures you have found by name; unknown ones stay hidden.
            const QString query=bestiarySearch ? bestiarySearch->text().trimmed() : QString();
            if(!query.isEmpty() && (!unlock || !name.contains(query,Qt::CaseInsensitive))) continue;
            if(habitatBox && habitatBox->currentIndex()>0 && !row.at(7).toArray().contains(habitatBox->currentText())) continue;
            auto *item=new QListWidgetItem(unlock ? name : "???");
            item->setSizeHint(QSize(80,86));
            item->setTextAlignment(Qt::AlignHCenter|Qt::AlignTop);
            item->setData(Qt::UserRole,netId);
            item->setData(Qt::UserRole+1,row);
            item->setToolTip(unlock ? QString("%1 · %2 killed").arg(name).arg(row.at(4).toInt()) : "Not found yet");
            if(!unlock) item->setForeground(QColor("#5d6d74"));
            bestiaryGrid->addItem(item);
            portraitQueue<<item;
            if(netId==keep) bestiaryGrid->setCurrentItem(item);
        }
        portraitLoader.start(15);
    }
    void loadPortraits() {
        // A few sheets per tick keeps the panel responsive while portraits decode.
        for(int n=0; n<12 && !portraitQueue.isEmpty(); ++n) {
            auto *item=portraitQueue.takeFirst();
            const auto row=item->data(Qt::UserRole+1).toJsonArray();
            const QPixmap image=portrait(row.at(1).toInt(),row.at(2).toInt(),row.at(3).toInt()>0);
            if(!image.isNull()) item->setIcon(image);
        }
        if(portraitQueue.isEmpty()) portraitLoader.stop();
    }
    void inspectBestiary(QListWidgetItem *item) {
        if(!item || !gamePort) return;
        const auto row=item->data(Qt::UserRole+1).toJsonArray();
        const int id=openDetails(row.at(3).toInt() ? row.at(6).toString() : "Unknown creature","Loading bestiary entry…");
        auto request=QJsonObject{{"version",1},{"kind","bestiary_entry"},{"token",token},{"requestId",id},{"netId",row.at(0).toInt()}};
        socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
    }
    void showBestiaryEntry(const QJsonObject &obj) {
        if(!detailsPage || !detailsPage->isVisible() || obj.value("requestId").toInt()!=inspectionRequest) return;
        detailText->setProperty("waiting",false);
        const int unlock=obj.value("unlock").toInt();
        if(unlock==0) { setDetailText("Not found yet. Meet or defeat this creature to learn about it."); return; }
        const auto esc=[](const QString &t){return t.toHtmlEscaped();};
        const QString category=obj.value("category").toString();
        QString html="<h3>"+esc(obj.value("name").toString())+"</h3><p>"+
            (category=="town" ? "Town NPC" : category=="critter" ? "Critter" : category=="boss" ? "Boss" : "Enemy")+
            (obj.value("rare").toBool() ? " · rare" : "")+QString(" · %1 killed</p>").arg(obj.value("kills").toInt());
        QStringList habitats;
        for(const auto h:obj.value("habitats").toArray()) habitats<<esc(h.toString());
        if(!habitats.isEmpty()) html+="<p><b>Found in:</b> "+habitats.join(", ")+"</p>";
        const auto stats=obj.value("stats").toObject();
        if(!stats.isEmpty())
            html+=QString("<p><b>Life</b> %1 · <b>Damage</b> %2 · <b>Defense</b> %3 · <b>Knockback taken</b> %4%</p>")
                .arg(stats.value("life").toInt()).arg(stats.value("damage").toInt()).arg(stats.value("defense").toInt())
                .arg(qRound(stats.value("knockback").toDouble()*100))
                +(stats.value("coins").toVariant().toLongLong()>0 ? "<p><b>Coins</b> "+coinText(stats.value("coins").toVariant().toLongLong())+"</p>" : "");
        else if(unlock<2) html+="<p style=\"color:#a7bac1\">Defeat more of these to see their stats, description and drops.</p>";
        const QString flavor=plainChat(obj.value("flavor").toString());
        if(!flavor.isEmpty()) html+="<p><i>"+esc(flavor)+"</i></p>";
        const auto drops=obj.value("drops").toArray();
        if(!drops.isEmpty()) {
            html+="<p><b>Drops</b></p>";
            auto *doc=detailText->document();
            for(const auto value:drops) {
                const auto d=value.toObject();
                const int type=d.value("type").toInt();
                QString icon;
                const QImage sprite=loadIcon("Item",type);
                if(!sprite.isNull()) {
                    const QUrl url(QString("icon:%1").arg(type));
                    doc->addResource(QTextDocument::ImageResource,url,sprite.scaled(24,24,Qt::KeepAspectRatio,Qt::FastTransformation));
                    icon=QString("<img src=\"%1\" style=\"vertical-align:middle\"> ").arg(url.toString());
                }
                QString line=esc(d.value("name").toString());
                if(d.value("caught").toBool()) line+=" (catch with a bug net)";
                else {
                    const int lo=d.value("min").toInt(), hi=d.value("max").toInt();
                    if(lo!=hi) line+=QString(" (%1–%2)").arg(lo).arg(hi); else if(lo>1) line+=QString(" (%1)").arg(lo);
                    const double rate=d.value("rate").toDouble();
                    line+=rate<0 ? " · ???" : rate>=1 ? " · 100%" : QString(" · %1%").arg(rate*100,0,'g',rate<0.001 ? 4 : 3);
                }
                html+="<p style=\"margin:2px 0\">"+icon+line+"</p>";
            }
            if(unlock<4) html+="<p style=\"color:#a7bac1\">Drop chances show after more kills.</p>";
        }
        detailText->setHtml(html);
        detailText->verticalScrollBar()->setValue(0);
    }
    // The panel never takes keyboard focus from the game, so search boxes get their own keypad.
    QWidget *makeKeypad(QLineEdit *target) {
        auto *keypad=new QWidget;
        auto *keyGrid=new QGridLayout(keypad);
        keyGrid->setContentsMargins(0,0,0,0); keyGrid->setSpacing(2);
        const QStringList keyRows{"QWERTYUIOP","ASDFGHJKL","ZXCVBNM"};
        for(int row=0; row<keyRows.size(); ++row) for(int col=0; col<keyRows[row].size(); ++col) {
            const QString key=keyRows[row].mid(col,1);
            auto *button=new QPushButton(key);
            button->setFocusPolicy(Qt::NoFocus); button->setMinimumHeight(30);
            keyGrid->addWidget(button,row,col);
            connect(button,&QPushButton::clicked,this,[target,key]{target->setText(target->text()+key.toLower());});
        }
        const std::pair<const char*,int> special[]{{"Space",0},{"⌫",1},{"Clear",2}};
        for(const auto &[label,action]:special) {
            auto *button=new QPushButton(label);
            button->setFocusPolicy(Qt::NoFocus); button->setMinimumHeight(30);
            keyGrid->addWidget(button,2,7+action);
            connect(button,&QPushButton::clicked,this,[target,action=action]{
                QString text=target->text();
                if(action==0) text+=' '; else if(action==1) text.chop(1); else text.clear();
                target->setText(text);
            });
        }
        return keypad;
    }
    QWidget *buildBestiaryView() {
        bestiaryView=new QWidget;
        auto *layout=new QVBoxLayout(bestiaryView);
        layout->setContentsMargins(0,0,0,0); layout->setSpacing(4);
        auto *filters=new QHBoxLayout;
        bestiaryFilters=new QButtonGroup(this);
        for(const auto &[label,key]:{std::pair{"All","all"},{"Enemies","enemy"},{"Bosses","boss"},{"Critters","critter"},{"Town","town"},{"Found","found"}}) {
            auto *button=new QPushButton(label);
            button->setCheckable(true); button->setMinimumHeight(32); button->setProperty("filter",QString(key));
            bestiaryFilters->addButton(button); filters->addWidget(button);
            if(QString(key)=="all") button->setChecked(true);
        }
        connect(bestiaryFilters,&QButtonGroup::buttonClicked,this,[this]{filterBestiary();});
        layout->addLayout(filters);
        auto *searchRow=new QHBoxLayout;
        bestiarySearch=new QLineEdit;
        bestiarySearch->setPlaceholderText("Search creatures");
        bestiarySearch->setReadOnly(true);
        bestiarySearch->setFocusPolicy(Qt::NoFocus);
        bestiarySearch->setMinimumHeight(32);
        auto *bestiaryKeys=new QPushButton("Keys");
        bestiaryKeys->setCheckable(true); bestiaryKeys->setMinimumHeight(32);
        habitatBox=new QComboBox;
        habitatBox->addItem("All habitats");
        habitatBox->setMinimumHeight(32);
        connect(habitatBox,&QComboBox::currentIndexChanged,this,[this]{filterBestiary();});
        searchRow->addWidget(bestiarySearch,1); searchRow->addWidget(habitatBox); searchRow->addWidget(bestiaryKeys);
        layout->addLayout(searchRow);
        auto *bestiaryKeypad=makeKeypad(bestiarySearch);
        bestiaryKeypad->hide();
        layout->addWidget(bestiaryKeypad);
        connect(bestiaryKeys,&QPushButton::toggled,bestiaryKeypad,&QWidget::setVisible);
        connect(bestiarySearch,&QLineEdit::textChanged,this,[this]{filterBestiary();});
        bestiaryGrid=new QListWidget;
        bestiaryGrid->setViewMode(QListView::IconMode);
        bestiaryGrid->setIconSize(QSize(44,44));
        bestiaryGrid->setGridSize(QSize(84,90));
        bestiaryGrid->setResizeMode(QListView::Adjust);
        bestiaryGrid->setMovement(QListView::Static);
        bestiaryGrid->setTextElideMode(Qt::ElideRight);
        bestiaryGrid->setWordWrap(true);
        bestiaryGrid->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
        QScroller::grabGesture(bestiaryGrid->viewport(),QScroller::TouchGesture);
        layout->addWidget(bestiaryGrid,1);
        bestiaryInfo=new QLabel("Loading bestiary…");
        layout->addWidget(bestiaryInfo);
        connect(bestiaryGrid,&QListWidget::itemClicked,this,[this](QListWidgetItem *item){inspectBestiary(item);});
        connect(&portraitLoader,&QTimer::timeout,this,[this]{loadPortraits();});
        bestiaryView->hide();
        return bestiaryView;
    }
    QWidget *buildPeoplePage() {
        peoplePage=new QWidget;
        auto *page=new QVBoxLayout(peoplePage);
        page->setContentsMargins(0,0,0,0); page->setSpacing(4);
        bestiaryToggle=new QPushButton("Bestiary");
        bestiaryToggle->setCheckable(true); bestiaryToggle->setMinimumHeight(32); bestiaryToggle->hide();
        auto *top=new QHBoxLayout; top->addStretch(1); top->addWidget(bestiaryToggle);
        page->addLayout(top);
        peopleView=new QWidget;
        auto *layout=new QVBoxLayout(peopleView);
        layout->setContentsMargins(0,0,0,0); layout->setSpacing(4);
        page->addWidget(peopleView,1);
        page->addWidget(buildBestiaryView(),1);
        connect(bestiaryToggle,&QPushButton::toggled,this,[this](bool on){
            peopleView->setVisible(!on); bestiaryView->setVisible(on);
            if(on) requestBestiary(); else requestPeople();
        });
        peopleList=new QListWidget;
        peopleList->setIconSize(QSize(28,28));
        peopleList->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
        QScroller::grabGesture(peopleList->viewport(),QScroller::TouchGesture);
        layout->addWidget(peopleList,1);
        auto *buttons=new QHBoxLayout;
        checkRoom=new QPushButton("Check room here"); moveIn=new QPushButton("Move in here"); moveOut=new QPushButton("Move out");
        for(auto *button:{checkRoom,moveIn,moveOut}) { button->setMinimumHeight(36); buttons->addWidget(button); }
        layout->addLayout(buttons);
        housingResult=new QLabel("Stand inside a room, then check it or move the selected NPC in.");
        housingResult->setTextFormat(Qt::PlainText); housingResult->setWordWrap(true);
        layout->addWidget(housingResult);
        connect(checkRoom,&QPushButton::clicked,this,[this]{housing("check");});
        connect(moveIn,&QPushButton::clicked,this,[this]{housing("move");});
        connect(moveOut,&QPushButton::clicked,this,[this]{housing("evict");});
        connect(peopleList,&QListWidget::currentItemChanged,this,[this]{updatePeopleButtons();});
        connect(&peopleRefresh,&QTimer::timeout,this,[this]{requestPeople();});
        updatePeopleButtons();
        return peoplePage;
    }
    QWidget *buildNearbyPage() {
        nearbyPage=new QWidget;
        auto *layout=new QVBoxLayout(nearbyPage);
        layout->setContentsMargins(0,0,0,0); layout->setSpacing(4);
        nearbyPick=new QWidget;
        auto *pick=new QVBoxLayout(nearbyPick);
        pick->setContentsMargins(0,0,0,0);
        auto *hint=new QLabel("Town NPCs close enough to talk to");
        pick->addWidget(hint);
        nearbyList=new QListWidget;
        nearbyList->setIconSize(QSize(28,28));
        QScroller::grabGesture(nearbyList->viewport(),QScroller::TouchGesture);
        pick->addWidget(nearbyList,1);
        talkButton=new QPushButton("Talk"); talkButton->setMinimumHeight(36); talkButton->setEnabled(false);
        pick->addWidget(talkButton);
        layout->addWidget(nearbyPick,1);
        connect(nearbyList,&QListWidget::currentItemChanged,this,[this]{talkButton->setEnabled(nearbyList->currentItem()!=nullptr);});
        connect(talkButton,&QPushButton::clicked,this,[this]{
            auto *row=nearbyList->currentItem();
            if(row) talk("start",{{"npc",row->data(Qt::UserRole).toInt()},{"type",row->data(Qt::UserRole+1).toInt()}});
        });
        talkView=new QWidget;
        auto *view=new QVBoxLayout(talkView);
        view->setContentsMargins(0,0,0,0); view->setSpacing(4);
        talkName=new QLabel; talkName->setTextFormat(Qt::PlainText);
        QFont bold=font(); bold.setBold(true); talkName->setFont(bold);
        view->addWidget(talkName);
        talkText=new QLabel; talkText->setTextFormat(Qt::PlainText); talkText->setWordWrap(true);
        talkText->setAlignment(Qt::AlignTop|Qt::AlignLeft);
        talkText->setStyleSheet("background:#232c34;border:1px solid #37454b;border-radius:4px;padding:6px;");
        talkScroll=new QScrollArea;
        talkScroll->setWidgetResizable(true); talkScroll->setFrameShape(QFrame::NoFrame);
        talkScroll->setWidget(talkText);
        QScroller::grabGesture(talkScroll->viewport(),QScroller::TouchGesture);
        view->addWidget(talkScroll,1);
        talkButtons=new QGridLayout; talkButtons->setSpacing(4);
        view->addLayout(talkButtons);
        shopView=new QWidget;
        auto *shop=new QVBoxLayout(shopView);
        shop->setContentsMargins(0,0,0,0); shop->setSpacing(4);
        shopList=new QListWidget;
        shopList->setIconSize(QSize(28,28));
        shopList->setUniformItemSizes(true);
        shopList->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
        QScroller::grabGesture(shopList->viewport(),QScroller::TouchGesture);
        shop->addWidget(shopList,1);
        shopMoney=new QLabel; shopMoney->setTextFormat(Qt::PlainText); shopMoney->setWordWrap(true);
        shop->addWidget(shopMoney);
        buyOne=new QPushButton("Buy 1"); buyOne->setMinimumHeight(36); buyOne->setEnabled(false);
        // Holding Buy 1 repeats, like holding the mouse on a shop slot.
        buyOne->setAutoRepeat(true); buyOne->setAutoRepeatDelay(500); buyOne->setAutoRepeatInterval(250);
        shopDetails=new QPushButton("Details"); shopDetails->setMinimumHeight(36); shopDetails->setEnabled(false);
        auto *shopButtons=new QHBoxLayout; shopButtons->setSpacing(4);
        shopButtons->addWidget(buyOne,2); shopButtons->addWidget(shopDetails,1);
        shop->addLayout(shopButtons);
        shopView->hide();
        view->addWidget(shopView,3);
        connect(shopList,&QListWidget::currentItemChanged,this,[this]{
            buyOne->setEnabled(shopList->currentItem()!=nullptr);
            shopDetails->setEnabled(shopList->currentItem()!=nullptr);
        });
        connect(shopDetails,&QPushButton::clicked,this,[this]{
            if(auto *row=shopList->currentItem()) inspect("shop",row->data(Qt::UserRole+2).toJsonObject(),"Shop");
        });
        connect(buyOne,&QPushButton::clicked,this,[this]{
            auto *row=shopList->currentItem();
            if(row) sendInventoryRequest({{"kind","shop_buy"},{"slot",row->data(Qt::UserRole).toInt()},{"type",row->data(Qt::UserRole+1).toInt()}});
        });
        talkView->hide();
        layout->addWidget(talkView,1);
        return nearbyPage;
    }
protected:
    void resizeEvent(QResizeEvent *) override {
        if(detailsPage) detailsPage->setGeometry(rect());
        if(flashes) flashes->setGeometry(rect());
    }
    bool eventFilter(QObject *watched, QEvent *event) override {
        if((watched==hp || watched==mana) && event->type()==QEvent::MouseButtonRelease) { toggleHearts(); return true; }
        if(watched==detailsPage && (event->type()==QEvent::Show || event->type()==QEvent::Hide) && !event->spontaneous())
            uiSound(event->type()==QEvent::Show ? "open" : "close");
        return QWidget::eventFilter(watched,event);
    }
public:
    void tapSound() { uiSound("tick"); }
protected:
    void paintEvent(QPaintEvent *) override {
        if(!backdropOn) return;
        QPainter p(this);
        backdrop.paint(p,rect());
    }
public:
    void showTabForTest(int index) { if(index>=0 && index<tabs->count()) tabs->setCurrentIndex(index); }
    Panel(quint16 port, QString session) : token(std::move(session)), patchSignature("TDP\x01"+token.toUtf8()) {
        setWindowTitle("Terraria Dual Screen Steam");
        resize(620,540);
        // Widgets built later under the style sheet take the application font, not the
        // panel's, so the panel font is made the application font.
        QApplication::setFont(QFont("Sans Serif", 12));
        setFont(QApplication::font());
        flashes=new FlashOverlay(this);
        if(!backdropOn) setStyleSheet("QWidget{background:#1b2229;color:#edf1f3;} QTabBar::tab{padding:10px 14px;background:#282f38;} QTabBar::tab:selected{background:#36564b;} QPushButton:checked{background:#36564b;border:1px solid #6fbf9a;} QProgressBar{border:1px solid #53606a;border-radius:4px;text-align:center;min-height:26px;} QProgressBar#hp::chunk{background:#9e4f54;} QProgressBar#mana::chunk{background:#466ba1;}");
        // Over the backdrop the pages are see-through; controls keep their own panels.
        else setStyleSheet("QWidget{background:transparent;color:#edf1f3;} "
            "QPushButton{background:rgba(40,47,56,235);border:1px solid #4a5661;border-radius:4px;padding:5px 10px;} "
            "QPushButton:pressed{background:#36564b;} QPushButton:disabled{color:#6b7780;} "
            "QPushButton:checked{background:#36564b;border:1px solid #6fbf9a;} "
            "QListWidget,QTextBrowser,QLineEdit,QComboBox{background:rgba(20,26,32,225);border:1px solid #3a4650;} "
            "QComboBox QAbstractItemView{background:#1b2229;} QWidget#detailsPage{background:#1b2229;} "
            "QTabWidget::pane{background:rgba(22,28,34,140);border:none;} "
            "QTabBar::tab{padding:10px 14px;background:rgba(40,47,56,220);} QTabBar::tab:selected{background:#36564b;} "
            "QProgressBar{border:1px solid #53606a;border-radius:4px;text-align:center;min-height:26px;background:rgba(20,26,32,200);} "
            "QProgressBar#hp::chunk{background:#9e4f54;} QProgressBar#mana::chunk{background:#466ba1;}");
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
        vitalsBars=new QWidget;
        auto *vitals=new QHBoxLayout(vitalsBars);
        vitals->setContentsMargins(0,0,0,0);
        vitals->addWidget(hp); vitals->addWidget(mana);
        layout->addWidget(vitalsBars);
        hearts=new HeartsView(images);
        hearts->onTap=[this]{toggleHearts();};
        layout->addWidget(hearts);
        for(auto *bar:{hp,mana}) { bar->installEventFilter(this); bar->setToolTip("Tap to show hearts and stars"); }
        showHearts=QSettings("terrariads-panel","panel").value("vitals/hearts",false).toBool();
        updateVitalsMode();
        auto *worldInfo=new QHBoxLayout;
        stats = new QLabel("Defense —");
        worldInfo->addWidget(stats);
        pauseButton=new QPushButton("Pause");
        pauseButton->setMinimumHeight(30); pauseButton->hide();
        connect(pauseButton,&QPushButton::clicked,this,[this]{
            if(!gamePort) return;
            const bool on=pauseButton->text()=="Pause";
            auto request=QJsonObject{{"version",1},{"kind","pause"},{"token",token},{"on",on}};
            socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
        });
        worldInfo->addWidget(pauseButton);
        location = new QLabel;
        location->setAlignment(Qt::AlignRight|Qt::AlignVCenter);
        worldInfo->addWidget(location,1);
        layout->addLayout(worldInfo);
        buffStrip=new QScrollArea;
        buffStrip->setFrameShape(QFrame::NoFrame);
        buffStrip->setWidgetResizable(true);
        buffStrip->setHorizontalScrollBarPolicy(Qt::ScrollBarAlwaysOff);
        buffStrip->setVerticalScrollBarPolicy(Qt::ScrollBarAlwaysOff);
        buffStrip->setFixedHeight(34);
        QScroller::grabGesture(buffStrip->viewport(),QScroller::TouchGesture);
        auto *buffContent=new QWidget;
        buffLayout=new QHBoxLayout(buffContent);
        buffLayout->setContentsMargins(0,0,0,0);
        buffLayout->setSizeConstraint(QLayout::SetMinimumSize);
        buffHint=new QLabel("No active buffs");
        buffHint->setTextFormat(Qt::PlainText);
        buffLayout->addWidget(buffHint,1);
        endBuff=new QPushButton("End buff"); endBuff->hide();
        connect(endBuff,&QPushButton::clicked,this,[this]{
            if(selectedBuff.isEmpty()) return;
            equipmentExtra({{"action","buff"},{"index",selectedBuff.value("index")},{"type",selectedBuff.value("type")}});
            endBuff->hide();
        });
        buffLayout->addWidget(endBuff);
        buffStrip->setWidget(buffContent);
        layout->addWidget(buffStrip);
        infoStrip=new QScrollArea;
        infoStrip->setFrameShape(QFrame::NoFrame);
        infoStrip->setWidgetResizable(true);
        infoStrip->setHorizontalScrollBarPolicy(Qt::ScrollBarAlwaysOff);
        infoStrip->setVerticalScrollBarPolicy(Qt::ScrollBarAlwaysOff);
        infoStrip->setFixedHeight(34);
        QScroller::grabGesture(infoStrip->viewport(),QScroller::TouchGesture);
        auto *infoContent=new QWidget;
        infoLayout=new QHBoxLayout(infoContent);
        infoLayout->setContentsMargins(0,0,0,0);
        infoLayout->setSizeConstraint(QLayout::SetMinimumSize);
        infoLayout->addStretch(1);
        infoStrip->setWidget(infoContent);
        infoStrip->hide();
        layout->addWidget(infoStrip);
        tabs = new QTabWidget;
        auto load=[this](const QString &kind,int type){return loadIcon(kind,type);};
        inventory = new ItemGrid(false,load); gear = new ItemGrid(true,load); map = new MapView;
        const auto inspectSlot=[this](const QString &container,const QJsonObject &item,const QString &slot){
            inspect(container,item,slot);
        };
        inventory->onDetails=inspectSlot; gear->onDetails=inspectSlot;
        inventory->onHold=[this](int slot){selectHotbar(slot);};
        inventory->onMove=[this](int from,int to,int fromType,int toType){moveItem(from,to,fromType,toType);};
        const auto equipSlot=[this](const QString &container,int slot,int type){equipItem(container,slot,type);};
        inventory->onEquip=equipSlot; gear->onEquip=equipSlot;
        inventory->onTrash=[this](int slot,int type,int trashType){trashItem(slot,type,trashType);};
        inventory->onSort=[this]{sendInventoryRequest({{"kind","item_action"},{"action","sort"}});};
        chestGrid=new ItemGrid(false,load); chestGrid->setChestMode();
        chestGrid->onDetails=inspectSlot;
        inventory->onStore=[this](int slot,int type){storeOrSell(slot,type);};
        chestGrid->onTake=[this](int slot,int type){chestRequest("chest_take",{{"slot",slot},{"type",type}});};
        inventory->onItemAction=[this](const QString &action,int slot,int type){
            sendInventoryRequest({{"kind","item_action"},{"action",action},{"slot",slot},{"type",type}});
        };
        for(auto *grid:{inventory,gear,chestGrid}) {
            grid->tabAt=[this](QPointF global){return dropTabAt(global);};
            grid->onTabHover=[this](const QString &tab){highlightDropTab(tab);};
        }
        chestPage=new QWidget;
        auto *chestLayout=new QVBoxLayout(chestPage);
        chestLayout->setContentsMargins(0,0,0,0); chestLayout->setSpacing(4);
        chestTitle=new QLabel("Chest");
        chestTitle->setTextFormat(Qt::PlainText);
        chestLayout->addWidget(chestTitle);
        auto *chestButtons=new QHBoxLayout;
        for(const auto &[label,action]:{std::pair{"Loot all","loot"},{"Deposit all","deposit"},
                                         {"Quick stack","stack"},{"Restock","restock"}}) {
            auto *button=new QPushButton(label);
            button->setMinimumHeight(36);
            chestButtons->addWidget(button);
            const QString name=action;
            connect(button,&QPushButton::clicked,this,[this,name]{chestRequest("chest_action",{{"action",name}});});
        }
        chestSort=new QPushButton("Sort");
        chestSort->setMinimumHeight(36); chestSort->hide();
        chestButtons->addWidget(chestSort);
        connect(chestSort,&QPushButton::clicked,this,[this]{chestRequest("item_action",{{"action","chest_sort"}});});
        chestLayout->addLayout(chestButtons);
        chestLayout->addWidget(chestGrid,1);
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
        auto *markControls=new QHBoxLayout;
        markButton=new QPushButton("Mark"); markButton->setCheckable(true);
        markHere=new QPushButton("Mark here");
        markDelete=new QPushButton("Delete");
        for(auto *button:{markButton,markHere,markDelete}) {
            button->setMinimumHeight(36); markControls->addWidget(button);
        }
        connect(markButton,&QPushButton::toggled,map,[this](bool on){map->setMarking(on); map->updateInfo();});
        connect(markHere,&QPushButton::clicked,map,[this]{addWaypoint(map->player());});
        connect(markDelete,&QPushButton::clicked,map,[this]{
            auto marks=map->waypoints();
            const int index=map->selectedWaypoint();
            if(index<0 || index>=marks.size()) return;
            marks.removeAt(index);
            map->setWaypoints(marks);
            saveWaypoints();
        });
        map->onMark=[this](QPoint tile){addWaypoint(tile);};
        map->placeIcon=[this](const QString &kind){
            const QString key=kind=="spawn" ? "UI/SpawnPoint" : kind=="bed" ? "UI/SpawnBed" : "MapDeath";
            if(auto *cached=icons.object(key)) return *cached;
            const QImage image=readTerrariaTexture(QDir(images).filePath(key+".xnb"));
            icons.insert(key,new QImage(image),qMax(256,int(image.sizeInBytes())));
            return image;
        };
        map->headIcon=[this](bool boss,int head){
            const QString key=QString(boss?"NPC_Head_Boss_%1":"NPC_Head_%1").arg(head);
            if(auto *cached=icons.object(key)) return *cached;
            const QImage image=readTerrariaTexture(QDir(images).filePath(key+".xnb"));
            icons.insert(key,new QImage(image),qMax(256,int(image.sizeInBytes())));
            return image;
        };
        map->onTileQuery=[this](QPoint tile){
            if(!gamePort) return;
            auto request=QJsonObject{{"version",1},{"kind","map_tile"},{"token",token},{"requestId",++tileRequest},{"x",tile.x()},{"y",tile.y()}};
            socket.writeDatagram(QJsonDocument(request).toJson(QJsonDocument::Compact),QHostAddress::LocalHost,gamePort);
        };
        map->onMarksChanged=[this]{updateMarkButtons();};
        mapLayout->addLayout(markControls);
        mapLayout->addWidget(map,1);
        auto *mapInfo=new QLabel("Waiting for explored map…");
        mapInfo->setAlignment(Qt::AlignCenter);
        map->onInfo=[mapInfo](const QString &info){mapInfo->setText(info);};
        mapLayout->addWidget(mapInfo);
        inventoryPage=new QWidget;
        auto *inventoryLayout=new QVBoxLayout(inventoryPage);
        inventoryLayout->setContentsMargins(0,0,0,0); inventoryLayout->setSpacing(4);
        auto *chips=new QHBoxLayout;
        auto *chipGroup=new QButtonGroup(this);
        int chipIndex=0;
        for(const char *label:{"All","Weapons","Tools","Armour","Potions","Blocks"}) {
            auto *chip=new QPushButton(label);
            chip->setCheckable(true); chip->setMinimumHeight(30); chip->setChecked(chipIndex==0);
            chipGroup->addButton(chip,chipIndex++); chips->addWidget(chip);
        }
        connect(chipGroup,&QButtonGroup::idClicked,this,[this](int id){inventory->setCategoryFilter(id);});
        inventoryLayout->addLayout(chips);
        inventoryLayout->addWidget(inventory,1);
        tabs->addTab(inventoryPage, "Inventory");
        auto *gearPage=new QWidget;
        auto *gearLayout=new QVBoxLayout(gearPage);
        gearLayout->setContentsMargins(0,0,0,0); gearLayout->setSpacing(4);
        auto *gearButtons=new QHBoxLayout;
        petButton=new QPushButton("Pet"); lightButton=new QPushButton("Light");
        for(auto *button:{petButton,lightButton}) { button->setMinimumHeight(34); button->hide(); gearButtons->addWidget(button); }
        connect(petButton,&QPushButton::clicked,this,[this]{equipmentExtra({{"action","pet"}});});
        connect(lightButton,&QPushButton::clicked,this,[this]{equipmentExtra({{"action","light"}});});
        gearButtons->addStretch(1);
        for(int i=0;i<3;++i) {
            auto *button=new QPushButton(QString("Loadout %1").arg(i+1));
            button->setCheckable(true); button->setMinimumHeight(34); button->hide();
            connect(button,&QPushButton::clicked,this,[this,i,button]{
                button->setChecked(!button->isChecked());
                equipmentExtra({{"action","loadout"},{"index",i}});
            });
            loadoutButtons<<button; gearButtons->addWidget(button);
        }
        gearLayout->addLayout(gearButtons);
        gearLayout->addWidget(gear,1);
        gear->onVisibility=[this](int slot){equipmentExtra({{"action","visibility"},{"slot",slot}});};
        tabs->addTab(gearPage, "Equipment");
        tabs->addTab(mapPage, "Map");
        tabs->addTab(chestPage, "Chest");
        craftPage=new QWidget;
        auto *craftLayout=new QVBoxLayout(craftPage);
        craftLayout->setContentsMargins(0,0,0,0); craftLayout->setSpacing(4);
        craftInfo=new QLabel("Open to list craftable recipes");
        craftInfo->setTextFormat(Qt::PlainText);
        craftLayout->addWidget(craftInfo);
        // The panel never takes keyboard focus from the game, so search has its own keypad.
        auto *searchRow=new QHBoxLayout;
        recipeSearch=new QLineEdit;
        recipeSearch->setPlaceholderText("Search recipes");
        recipeSearch->setReadOnly(true);
        recipeSearch->setFocusPolicy(Qt::NoFocus);
        recipeSearch->setMinimumHeight(32);
        auto *keysButton=new QPushButton("Keys");
        craftKeys=keysButton;
        keysButton->setCheckable(true);
        keysButton->setMinimumHeight(32);
        bannersButton=new QPushButton("Banners");
        bannersButton->setCheckable(true); bannersButton->setMinimumHeight(32); bannersButton->hide();
        // The Guide's lookup over every recipe item, not just what you can craft now.
        auto *lookUp=new QPushButton("Look up");
        lookUp->setMinimumHeight(32);
        connect(lookUp,&QPushButton::clicked,this,[this]{
            if(recipeSearch->text().trimmed().isEmpty()) actionFeedback="Type part of an item's name first, then Look up";
            else searchItems(recipeSearch->text());
            if(recipeSearch->text().trimmed().isEmpty()) actionFeedbackAge.restart();
        });
        searchRow->addWidget(recipeSearch,1); searchRow->addWidget(lookUp); searchRow->addWidget(keysButton); searchRow->addWidget(bannersButton);
        craftLayout->addLayout(searchRow);
        auto *keypad=makeKeypad(recipeSearch);
        keypad->hide();
        craftLayout->addWidget(keypad);
        connect(keysButton,&QPushButton::toggled,keypad,&QWidget::setVisible);
        recipeList=new QListWidget;
        recipeList->setIconSize(QSize(28,28));
        recipeList->setUniformItemSizes(true);
        recipeList->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
        QScroller::grabGesture(recipeList->viewport(),QScroller::TouchGesture);
        craftLayout->addWidget(recipeList,1);
        auto *craftButtons=new QHBoxLayout;
        craftOne=new QPushButton("Craft 1"); craftTen=new QPushButton("Craft 10"); craftMax=new QPushButton("Craft all");
        craftDetails=new QPushButton("Details");
        for(auto *button:{craftDetails,craftOne,craftTen,craftMax}) { button->setMinimumHeight(36); craftButtons->addWidget(button); }
        craftLayout->addLayout(craftButtons);
        bannerList=new QListWidget;
        bannerList->setIconSize(QSize(28,28));
        bannerList->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
        QScroller::grabGesture(bannerList->viewport(),QScroller::TouchGesture);
        bannerList->hide();
        craftLayout->insertWidget(craftLayout->indexOf(recipeList)+1,bannerList,1);
        bannerRow=new QWidget;
        auto *bannerButtons=new QHBoxLayout(bannerRow);
        bannerButtons->setContentsMargins(0,0,0,0);
        claimOne=new QPushButton("Claim 1"); claimAll=new QPushButton("Claim all");
        for(auto *button:{claimOne,claimAll}) { button->setMinimumHeight(36); bannerButtons->addWidget(button); }
        bannerRow->hide();
        craftLayout->addWidget(bannerRow);
        connect(claimOne,&QPushButton::clicked,this,[this]{claimBanner(false);});
        connect(claimAll,&QPushButton::clicked,this,[this]{claimBanner(true);});
        connect(bannerList,&QListWidget::currentItemChanged,this,[this]{updateBannerButtons();});
        connect(bannersButton,&QPushButton::toggled,this,[this,keysButton,keypad,craftButtons](bool on){
            recipeList->setVisible(!on); recipeSearch->setVisible(!on); keysButton->setVisible(!on);
            if(on) { keysButton->setChecked(false); keypad->hide(); }
            for(auto *button:{craftDetails,craftOne,craftTen,craftMax}) button->setVisible(!on);
            bannerList->setVisible(on); bannerRow->setVisible(on);
            Q_UNUSED(craftButtons);
            if(on) requestBanners(); else requestRecipes();
            updateBannerButtons();
        });
        // Holding Craft 1 repeats, like holding the craft button in the game.
        craftOne->setAutoRepeat(true); craftOne->setAutoRepeatDelay(500); craftOne->setAutoRepeatInterval(250);
        connect(craftOne,&QPushButton::clicked,this,[this]{craft(1);});
        connect(craftTen,&QPushButton::clicked,this,[this]{craft(10);});
        connect(craftMax,&QPushButton::clicked,this,[this]{craft(-1);});
        connect(craftDetails,&QPushButton::clicked,this,[this]{inspectRecipe();});
        connect(recipeSearch,&QLineEdit::textChanged,this,[this]{filterRecipes();});
        connect(recipeList,&QListWidget::currentItemChanged,this,[this]{updateCraftButtons();});
        updateCraftButtons();
        tabs->addTab(craftPage, "Craft");
        tabs->setTabVisible(tabs->indexOf(craftPage),false);
        // Recipes are listed only while the tab is open; the game is not scanned otherwise.
        connect(&craftRefresh,&QTimer::timeout,this,[this]{ if(bannersButton->isChecked()) requestBanners(); else requestRecipes(); });
        tabs->setTabVisible(tabs->indexOf(chestPage),false);
        tabs->addTab(buildNearbyPage(), "Nearby");
        tabs->addTab(buildPeoplePage(), "People");
        tabs->addTab(buildChatPage(), "Chat");
        tabs->setTabVisible(tabs->indexOf(chatPage),false);
        tabs->setTabVisible(tabs->indexOf(nearbyPage),false);
        tabs->setTabVisible(tabs->indexOf(peoplePage),false);
        layout->addWidget(tabs, 1);
        for(auto *grid:{inventory,gear,chestGrid}) grid->onDragStart=[this]{uiSound("grab");};
        connect(tabs,&QTabWidget::currentChanged,this,[this,mapPage](int index){
            bool mapActive=tabs->widget(index)==mapPage;
            map->setActive(mapActive);
            onMapTab=mapActive; updateVitalsMode();
            infoStrip->setVisible(!mapActive && !shownInfo.isEmpty()); pauseButton->setVisible(!mapActive && pauseAvailable);
            stats->setVisible(!mapActive);
            buffStrip->setVisible(!mapActive); location->setVisible(!mapActive);
            refreshItems();
            if(tabs->widget(index)==craftPage) { requestRecipes(); craftRefresh.start(2000); }
            else craftRefresh.stop();
            if(tabs->widget(index)==peoplePage) { if(bestiaryToggle->isChecked()) requestBestiary(); else requestPeople(); peopleRefresh.start(1500); }
            else peopleRefresh.stop();
            if(tabs->widget(index)==chatPage) { requestChat(); chatRefresh.start(1000); if(emoteToggle->isChecked()) requestEmotes(); }
            else chatRefresh.stop();
        });
        if (!socket.bind(QHostAddress::LocalHost, port, QUdpSocket::DontShareAddress))
            throw std::runtime_error(socket.errorString().toStdString());
        connect(&socket, &QUdpSocket::readyRead, this, [this] {
            while (socket.hasPendingDatagrams()) {
                auto d = socket.receiveDatagram(60001);
                if (d.senderAddress() != QHostAddress::LocalHost) continue;
                const auto data=d.data();
                if(data.startsWith("TDP\x01")) {
                    if(connected && d.senderPort()==gamePort) map->acceptBinaryPatch(data,patchSignature);
                    continue;
                }
                auto obj = decode(data,token);
                if (obj.value("kind").toString() == "state") { gamePort=d.senderPort(); state(obj); }
                else if (connected && obj.value("kind").toString() == "map") map->accept(obj);
                else if (connected && obj.value("kind").toString() == "map_patch") map->acceptPatch(obj);
                else if (connected && obj.value("kind").toString() == "map_pos") map->position(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="map_npcs")
                    map->setNpcs(obj.value("npcs").toArray());
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="map_tile") {
                    if(obj.value("requestId").toInt()==tileRequest)
                        map->showHint(!obj.value("explored").toBool() ? "Unexplored" :
                            obj.value("name").toString().isEmpty() ? "Nothing named here" : obj.value("name").toString());
                }
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="item_details")
                    showItemDetails(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="controller" &&
                         obj.value("action").toString()=="next_tab")
                    cycleTab();
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="hotbar_result")
                    hotbarResult(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="recipes")
                    showRecipes(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="recipe_details")
                    showRecipeDetails(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="item_search")
                    showItemSearch(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="recipe_lookup")
                    showRecipeLookup(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="banners")
                    showBanners(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="people")
                    showPeople(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="chat_log")
                    showChat(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="bestiary")
                    showBestiary(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="bestiary_entry")
                    showBestiaryEntry(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="emotes")
                    showEmotes(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="housing_result")
                    showHousing(obj);
                else if (connected && d.senderPort()==gamePort && obj.value("kind").toString()=="inventory_result")
                    moveResult(obj);
            }
        });
        connect(&watchdog, &QTimer::timeout, this, [this] {
            if (connected && age.elapsed() > 3500) {
                connected = false; gamePort=0; mapRequestAge.invalidate();
                if(detailsPage) detailsPage->hide();
                awaitingHotbar=false; awaitingMove=false; actionFeedbackAge.invalidate();
                inventory->setHotbarControl(false); inventory->setInventoryControl(false);
                inventory->setEquipControl(false); gear->setEquipControl(false); inventory->setTrashControl(false);
                itemActions.clear(); inventory->setSortControl(false); chestSort->hide();
                pauseAvailable=false; pauseButton->hide(); refreshInfo({});
                petButton->hide(); lightButton->hide(); for(auto *button:loadoutButtons) button->hide();
                bannersButton->setChecked(false); bannersButton->hide(); bannerList->clear(); shownBanners={};
                gear->setHiddenAccessories({});
                setOpenChest(-1); chestGrid->setStoreControl(false); resetTown(); resetChat();
                craftControl=false; tabs->setTabVisible(tabs->indexOf(craftPage),false);
                recipeList->clear(); shownRecipes={}; updateCraftButtons();
                status->setText("Waiting for single-player world...");
                header->setText("Terraria Dual Screen");
                stats->setText("Defense —"); refreshBuffs({});
                hp->reset(); mana->reset(); inventory->reset(); gear->reset();
                inventoryData={}; gearData={}; dyeData={}; trashData={}; selected=-1; location->clear(); map->reset();
                worldKey.clear(); map->setWaypoints({}); updateMarkButtons();
            }
        });
        watchdog.start(500);
    }
};

int main(int argc, char **argv)
{
    QApplication app(argc, argv);
    SoundFilter soundFilter;
    app.installEventFilter(&soundFilter);
    TapFilter tapFilter;
    app.installEventFilter(&tapFilter);
    QCommandLineParser parser;
    parser.addHelpOption();
    parser.addOption({"port", "UDP loopback port", "port"});
    parser.addOption({"fullscreen", "Fullscreen panel"});
    parser.addOption({"no-focus", "Open without taking keyboard focus"});
    parser.addOption({"claim-bottom", "Claim Armada Gamescope secondary window"});
    parser.addOption({"self-test", "Test protocol decoding"});
    parser.addOption({"screenshot", "Save a picture of the panel after a few seconds, then quit (for tests)", "file"});
    parser.addOption({"screenshot-tab", "Tab to show for --screenshot", "index"});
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
        const QByteArray signature("TDP\x01test");
        QByteArray binary=signature;
        for(qint32 field:{0,1,0,1,1,1,1}) {
            char encoded[sizeof(qint32)];
            qToLittleEndian(field,encoded);
            binary.append(encoded,sizeof(encoded));
        }
        binary.append(QByteArray::fromHex("112233"));
        view.acceptBinaryPatch(binary,"TDP\x01wrong");
        if(view.detailPixelForTest(1,1)!=QColor(255,0,0)) return 10;
        view.acceptBinaryPatch(binary,signature);
        if(view.detailPixelForTest(1,1)!=QColor(17,34,51)) return 11;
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
        // Touch scrolling: a drag must not select the row it started on, a tap must.
        QListWidget list;
        for(int i=0;i<40;++i) list.addItem(QString("Row %1").arg(i));
        list.resize(200,200); list.show();
        QScroller::grabGesture(list.viewport(),QScroller::TouchGesture);
        const QPointF row=list.visualItemRect(list.item(1)).center();
        const auto mouse=[&](QEvent::Type type,QPointF at,Qt::MouseButtons buttons){
            QMouseEvent event(type,at,list.viewport()->mapToGlobal(at),type==QEvent::MouseMove ? Qt::NoButton : Qt::LeftButton,buttons,Qt::NoModifier);
            QCoreApplication::sendEvent(list.viewport(),&event);
        };
        mouse(QEvent::MouseButtonPress,row,Qt::LeftButton);
        if(list.currentRow()!=-1) return 12;
        mouse(QEvent::MouseMove,row+QPointF(0,60),Qt::LeftButton);
        mouse(QEvent::MouseButtonRelease,row+QPointF(0,60),Qt::NoButton);
        if(list.currentRow()!=-1) return 13;
        int clicked=-1;
        QObject::connect(&list,&QListWidget::itemClicked,[&](QListWidgetItem *item){clicked=list.row(item);});
        mouse(QEvent::MouseButtonPress,row,Qt::LeftButton);
        mouse(QEvent::MouseButtonRelease,row,Qt::NoButton);
        if(list.currentRow()!=1 || clicked!=1) return 14;
        // Drag and drop in the inventory grid.
        ItemGrid grid(false,[](const QString&,int){return QImage();});
        grid.resize(720,360); grid.show();
        grid.setInventoryControl(true); grid.setEquipControl(true);
        grid.setItems(QJsonArray{QJsonObject{{"slot",0},{"type",1},{"stack",1},{"name","Pick"}},
                                 QJsonObject{{"slot",3},{"type",2},{"stack",1},{"name","Claws"},{"equip",true}}});
        const auto drag=[&](QPointF from,QPointF to){
            const auto send=[&](QEvent::Type type,QPointF at,Qt::MouseButton button,Qt::MouseButtons buttons){
                QMouseEvent event(type,at,grid.mapToGlobal(at),button,buttons,Qt::NoModifier);
                QCoreApplication::sendEvent(&grid,&event);
            };
            send(QEvent::MouseButtonPress,from,Qt::LeftButton,Qt::LeftButton);
            send(QEvent::MouseMove,(from+to)/2,Qt::NoButton,Qt::LeftButton);
            send(QEvent::MouseMove,to,Qt::NoButton,Qt::LeftButton);
            send(QEvent::MouseButtonRelease,to,Qt::LeftButton,Qt::NoButton);
        };
        QList<int> moved; QString equipped;
        grid.onMove=[&](int from,int to,int,int){moved={from,to};};
        grid.onEquip=[&](const QString &container,int slot,int){equipped=QString("%1:%2").arg(container).arg(slot);};
        drag(grid.slotCenterForTest(0),grid.slotCenterForTest(15));
        if(moved!=QList<int>{0,15}) return 15;
        // Dropping on the Equipment tab equips, but only items the game would equip.
        grid.tabAt=[](QPointF){return QString("equipment");};
        drag(grid.slotCenterForTest(0),QPointF(360,-40));
        if(!equipped.isEmpty()) return 16;
        drag(grid.slotCenterForTest(3),QPointF(360,-40));
        if(equipped!="inventory:3") return 17;
        // A short wobble is a tap, not a drag.
        moved.clear();
        drag(grid.slotCenterForTest(0),grid.slotCenterForTest(0)+QPointF(5,0));
        if(!moved.isEmpty()) return 18;
        // Holding a dragged item at the left edge toggles favourite; passing by does not.
        QStringList performed;
        grid.onItemAction=[&](const QString &action,int slot,int){performed<<QString("%1:%2").arg(action).arg(slot);};
        grid.setItemActions({"favorite","split","drop","use"});
        grid.tabAt=nullptr;
        const auto send=[&](QEvent::Type type,QPointF at,Qt::MouseButton button,Qt::MouseButtons buttons){
            QMouseEvent event(type,at,grid.mapToGlobal(at),button,buttons,Qt::NoModifier);
            QCoreApplication::sendEvent(&grid,&event);
        };
        const QPointF first=grid.slotCenterForTest(0), edgePoint(4,first.y());
        drag(first,edgePoint);
        if(!performed.isEmpty()) return 19;
        send(QEvent::MouseButtonPress,first,Qt::LeftButton,Qt::LeftButton);
        send(QEvent::MouseMove,first+QPointF(-20,0),Qt::NoButton,Qt::LeftButton);
        send(QEvent::MouseMove,edgePoint,Qt::NoButton,Qt::LeftButton);
        QElapsedTimer hold; hold.start();
        while(hold.elapsed()<400) QCoreApplication::processEvents(QEventLoop::AllEvents,50);
        send(QEvent::MouseButtonRelease,edgePoint,Qt::LeftButton,Qt::NoButton);
        if(performed!=QStringList{"favorite:0"}) return 20;
        // Double-tapping a stack splits it.
        performed.clear();
        grid.setItems(QJsonArray{QJsonObject{{"slot",0},{"type",1},{"stack",30},{"name","Wood"}}});
        for(int tap=0;tap<2;++tap) {
            send(QEvent::MouseButtonPress,first,Qt::LeftButton,Qt::LeftButton);
            send(QEvent::MouseButtonRelease,first,Qt::LeftButton,Qt::NoButton);
        }
        if(performed!=QStringList{"split:0"}) return 21;
        // A damage flash tints the edges and leaves the middle alone.
        QWidget host; host.resize(300,300);
        host.setStyleSheet("QWidget{background:#1b2229;}");
        FlashOverlay overlay(&host);
        host.show();
        overlay.flash(0,1.0);
        const QImage shot=host.grab().toImage();
        const QColor corner=shot.pixelColor(2,2), middle=shot.pixelColor(150,150);
        if(corner.red()<middle.red()+60 || qAbs(middle.red()-0x1b)>6) return 22;
        return 0;
    }
    bool ok;
    uint port = parser.value("port").toUInt(&ok);
    QString token = qEnvironmentVariable("TERRARIADS_TOKEN");
    if (!ok || port < 1024 || port > 65535 || token.size() < 16) return 2;
    try {
        Panel panel(static_cast<quint16>(port), token);
        soundFilter.onTap=[&panel]{panel.tapSound();};
        if (parser.isSet("no-focus")) {
            panel.setWindowFlag(Qt::WindowDoesNotAcceptFocus);
            panel.setAttribute(Qt::WA_ShowWithoutActivating);
        }
        if (parser.isSet("fullscreen")) panel.showFullScreen(); else panel.show();
        if (parser.isSet("screenshot")) {
            const QString file=parser.value("screenshot");
            const int tab=parser.value("screenshot-tab").toInt();
            QTimer::singleShot(1500,&panel,[&panel,tab]{panel.showTabForTest(tab);});
            QTimer::singleShot(3000,&panel,[&panel,file]{
                if(!panel.grab().save(file)) qWarning("Could not save %s",qPrintable(file));
                QCoreApplication::quit();
            });
        }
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
