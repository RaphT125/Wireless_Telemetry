//
// Created by Raphael on 2026-10-23.
//

#ifndef WIRELESS_TELEMETRY_TELEMTRYREPSOITORY_H
#define WIRELESS_TELEMETRY_TELEMTRYREPSOITORY_H


#include <pqxx/pqxx>
#include <string>
#include <optional>
#include <stack>

#include "../../DataHandler/Header/ProcessedCanData.h"
#include "../../DataHandler/Header/PacketHandler.h"

class TelemtryRepsoitory {
public:
    explicit TelemtryRepsoitory(const std::string& initialPassword = {});
    void initializeSchema();
    void saveDatapoint(const std::vector<PacketHandler::datapoint>& points);
    void updateLinkStatus(std::uint32_t ip, const PacketHandler::linkState& link);
private:
    std::optional<pqxx::connection> m_conn;
    std::stack<std::vector<PacketHandler::datapoint>> m_buffer;
    void writeBatch(const std::vector<PacketHandler::datapoint>& points);
};


#endif //WIRELESS_TELEMETRY_TELEMTRYREPSOITORY_H
